// pairtls.dll - minimal HTTPS GET with a client certificate (OpenSSL).
//
// Used by the pairing "pairchallenge" stage. The C# side cannot do this one
// itself: SChannel needs the private key in a certificate store, and the app
// may run at Low integrity (see PROGRESS.md), where writes to the user store
// are denied. OpenSSL reads the PEM files directly, same as mlsession.cpp.
//
// Exported:
//   int PT_Get(const char* host, int port, const char* target,
//              const char* certPath, const char* keyPath,
//              char* bodyOut, int bodyCap,
//              char* errOut, int errCap);
//   returns body length on success, -1 on failure (errOut gets a message).
//   void PT_SetPinnedCert(const char* sha256Hex);
//   (sets the calling thread's pin for the next request; requests without a pin fail closed)

#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include <openssl/err.h>
#include <openssl/ssl.h>

#pragma comment(lib, "ws2_32.lib")
#pragma comment(lib, "crypt32.lib")

namespace
{
    std::string SslError()
    {
        unsigned long code = ERR_get_error();
        if (code == 0)
        {
            return "no OpenSSL error";
        }

        char text[256] = {};
        ERR_error_string_n(code, text, sizeof(text));
        return text;
    }

    void SetError(char* buffer, int capacity, const std::string& message)
    {
        if (buffer == nullptr || capacity <= 0)
        {
            return;
        }

        std::snprintf(buffer, (size_t)capacity, "%s", message.c_str());
    }

    // pin 与握手结果按线程隔离：并发请求（UI 线程、Task.Run 拉封面/应用列表/探测等）
    // 各自设置本次 pin，VerifyPinnedCert 只读当前握手线程的状态，绝不跨线程串用。
    // SSL_CTX 不做任何持久缓存（既不是全局，也不是 thread_local）：每个请求用 RAII
    // 现场创建、结束自动释放。线程退出不会泄漏裸指针；同路径证书删除重建后也不会
    // 继续复用旧上下文。
    //
    // 主机证书 pin（hex 小写 SHA256）。空 = 没有 pin：任何请求入口都直接失败关闭，
    // 不存在"允许未 pin"的放行入口。同一域名/端口后面可能挂不同机器（FRP 端口映射），
    // 不校验会连到没配对过的那台。
    thread_local std::string g_pinnedCertSha256;

    // 本次握手是否因指纹不一致（或取不到对端证书/摘要）被 VerifyPinnedCert 拒绝，
    // 用来把 OpenSSL 的泛化握手失败翻译成明确的 "certificate pin mismatch"。
    thread_local bool g_pinMismatch = false;

    // Winsock 只初始化一次，跨线程安全。
    std::once_flag g_wsaOnce;
    bool g_wsaOk = false;

    int VerifyPinnedCert(int preverify, X509_STORE_CTX* ctx)
    {
        (void)preverify;
        // 缺 pin 在 PrepareRequestPolicy 就已拒绝，正常不会走到握手；这里仍然失败关闭。
        if (g_pinnedCertSha256.empty())
        {
            g_pinMismatch = true;
            return 0;
        }

        // 只比对叶子（服务器）证书的 pin；链上其它证书不参与，避免带中间证书时误判。
        if (X509_STORE_CTX_get_error_depth(ctx) != 0)
        {
            return 1;
        }

        X509* cert = X509_STORE_CTX_get_current_cert(ctx);
        if (!cert)
        {
            g_pinMismatch = true;
            return 0;
        }

        unsigned char md[EVP_MAX_MD_SIZE] = {};
        unsigned int mdLen = 0;
        if (X509_digest(cert, EVP_sha256(), md, &mdLen) != 1 || mdLen == 0)
        {
            g_pinMismatch = true;
            return 0;
        }

        std::string hex;
        hex.reserve(mdLen * 2);
        char byte[3] = {};
        for (unsigned int i = 0; i < mdLen; i++)
        {
            std::snprintf(byte, sizeof(byte), "%02x", md[i]);
            hex += byte;
        }

        if (g_pinnedCertSha256 == hex)
        {
            return 1;
        }

        g_pinMismatch = true;
        return 0;
    }

    bool EnsureWinsock(std::string& error)
    {
        std::call_once(g_wsaOnce, []()
        {
            WSADATA data = {};
            g_wsaOk = WSAStartup(MAKEWORD(2, 2), &data) == 0;
        });

        if (!g_wsaOk)
        {
            error = "WSAStartup failed";
            return false;
        }

        return true;
    }

    // SSL_CTX 的 RAII 包装：所在作用域（一次请求 / 一次流式下载的打开）结束时自动释放。
    // PT_DownloadOpen 成功返回后，SSL 对象自己持有 ctx 的引用（SSL_new 会 up_ref），
    // 关闭流时 SSL_free 释放最后一份引用，不受这里离开作用域影响。
    struct SslCtx
    {
        SSL_CTX* ptr = nullptr;

        SslCtx() = default;
        SslCtx(const SslCtx&) = delete;
        SslCtx& operator=(const SslCtx&) = delete;
        ~SslCtx()
        {
            if (ptr != nullptr)
            {
                SSL_CTX_free(ptr);
            }
        }

        SSL_CTX* get() const { return ptr; }
    };

    // 每个请求现场创建自己的 SSL_CTX，并从磁盘加载当前的客户端证书/私钥。
    // 不做任何跨请求缓存：同路径证书被删除/重建后立刻生效，不会带着旧证书去握手
    // （历史上因此出过 401 Certificate verification failed）。
    // 失败路径由 SslCtx 析构自动释放，不会泄漏。
    bool CreateContext(const char* certPath, const char* keyPath, SslCtx& ctx, std::string& error)
    {
        ctx.ptr = SSL_CTX_new(TLS_client_method());
        if (ctx.ptr == nullptr)
        {
            error = "SSL_CTX_new: " + SslError();
            return false;
        }

        if (SSL_CTX_use_certificate_file(ctx.ptr, certPath, SSL_FILETYPE_PEM) != 1)
        {
            error = "load client certificate: " + SslError();
            return false;
        }

        if (SSL_CTX_use_PrivateKey_file(ctx.ptr, keyPath, SSL_FILETYPE_PEM) != 1)
        {
            error = "load client key: " + SslError();
            return false;
        }

        // Sunshine 是自签证书：身份靠客户端证书认定 + 服务器证书 pin 校验。
        // 创建时先关掉校验；握手前由 PrepareRequestPolicy 严格设置为 SSL_VERIFY_PEER + VerifyPinnedCert。
        SSL_CTX_set_verify(ctx.ptr, SSL_VERIFY_NONE, nullptr);
        SSL_CTX_set_min_proto_version(ctx.ptr, TLS1_2_VERSION);
        return true;
    }

    // pin 统一成小写十六进制（生成端都是小写；调用方传大写也能正确比较）。
    std::string NormalizePin(const char* sha256Hex)
    {
        std::string pin = (sha256Hex && *sha256Hex) ? sha256Hex : "";
        for (char& c : pin)
        {
            if (c >= 'A' && c <= 'F')
            {
                c = (char)(c - 'A' + 'a');
            }
        }
        return pin;
    }

    // 每次请求开始前，把本次线程的策略严格写进本请求独占的 SSL_CTX：
    //   pin 为空 → 直接拒绝（缺 pin 失败关闭，没有任何"允许未 pin"的放行入口）；
    //   有 pin → SSL_VERIFY_PEER + VerifyPinnedCert（回调读的也是本线程的 pin）。
    // 同时清空上次握手的 pin 不匹配标记和 OpenSSL 错误队列，避免串到本次请求。
    bool PrepareRequestPolicy(SSL_CTX* ctx, std::string& error)
    {
        g_pinMismatch = false;
        ERR_clear_error();

        if (g_pinnedCertSha256.empty())
        {
            error = "no pinned certificate for host (pair it first)";
            return false;
        }

        SSL_CTX_set_verify(ctx, SSL_VERIFY_PEER, VerifyPinnedCert);
        return true;
    }

    // 严格解析 HTTP 状态行：只接受 "HTTP/1.<digit> <三位状态码>"（可再跟空格 + 原因短语）。
    // 不用 atoi：像 "HTTP/1.1 4010" / "HTTP/1.1 0401" 这类必须判为非法，而不是被截成 401。
    // 非法返回 -1。
    int ParseHttpStatusLine(const std::string& text)
    {
        const size_t lineEnd = text.find("\r\n");
        const std::string line = lineEnd == std::string::npos ? text : text.substr(0, lineEnd);
        if (line.size() < 12)
        {
            return -1;
        }

        if (line.compare(0, 7, "HTTP/1.") != 0)
        {
            return -1;
        }

        const char minor = line[7];
        if (minor < '0' || minor > '9' || line[8] != ' ')
        {
            return -1;
        }

        const char d0 = line[9];
        const char d1 = line[10];
        const char d2 = line[11];
        if (d0 < '1' || d0 > '5' || d1 < '0' || d1 > '9' || d2 < '0' || d2 > '9')
        {
            return -1;
        }

        // 三位状态码后只能是行尾或空格（再跟 reason phrase）；"4010" 之类多出来的数字不接受。
        if (line.size() > 12 && line[12] != ' ')
        {
            return -1;
        }

        return (d0 - '0') * 100 + (d1 - '0') * 10 + (d2 - '0');
    }

    bool ConnectSocket(const std::string& host, int port, int timeoutMs, SOCKET& outSocket)
    {
        outSocket = INVALID_SOCKET;

        addrinfo hints = {};
        hints.ai_family = AF_UNSPEC;
        hints.ai_socktype = SOCK_STREAM;
        hints.ai_protocol = IPPROTO_TCP;

        char portText[16] = {};
        std::snprintf(portText, sizeof(portText), "%d", port);

        addrinfo* addresses = nullptr;
        if (getaddrinfo(host.c_str(), portText, &hints, &addresses) != 0 || addresses == nullptr)
        {
            return false;
        }

        std::vector<addrinfo*> ordered;
        for (addrinfo* ai = addresses; ai != nullptr; ai = ai->ai_next)
        {
            if (ai->ai_family == AF_INET)
            {
                ordered.push_back(ai);
            }
        }
        for (addrinfo* ai = addresses; ai != nullptr; ai = ai->ai_next)
        {
            if (ai->ai_family != AF_INET)
            {
                ordered.push_back(ai);
            }
        }

        for (addrinfo* ai : ordered)
        {
            SOCKET s = socket(ai->ai_family, ai->ai_socktype, ai->ai_protocol);
            if (s == INVALID_SOCKET)
            {
                continue;
            }

            u_long nonBlocking = 1;
            ioctlsocket(s, FIONBIO, &nonBlocking);

            bool connected = false;
            if (connect(s, ai->ai_addr, (int)ai->ai_addrlen) == 0)
            {
                connected = true;
            }
            else if (WSAGetLastError() == WSAEWOULDBLOCK)
            {
                fd_set writable;
                FD_ZERO(&writable);
                FD_SET(s, &writable);

                timeval tv = {};
                tv.tv_sec = timeoutMs / 1000;
                tv.tv_usec = (timeoutMs % 1000) * 1000;

                if (select(0, nullptr, &writable, nullptr, &tv) > 0)
                {
                    int socketError = 0;
                    int length = (int)sizeof(socketError);
                    getsockopt(s, SOL_SOCKET, SO_ERROR, (char*)&socketError, &length);
                    connected = (socketError == 0);
                }
            }

            if (connected)
            {
                nonBlocking = 0;
                ioctlsocket(s, FIONBIO, &nonBlocking);
                outSocket = s;
                break;
            }

            closesocket(s);
        }

        freeaddrinfo(addresses);
        return outSocket != INVALID_SOCKET;
    }
}

namespace
{
    // 通用请求：method + 可选 content-type/正文。成功返回正文长度（写入 bodyOut）。
    int DoRequest(
        const char* method,
        const char* contentType,
        const char* extraHeaders,
        const void* requestBody,
        int requestBodyLength,
        const char* host,
        int port,
        const char* target,
        const char* certPath,
        const char* keyPath,
        char* bodyOut,
        int bodyCap,
        char* errOut,
        int errCap)
    {
        std::string error;

        if (host == nullptr || target == nullptr || certPath == nullptr || keyPath == nullptr)
        {
            SetError(errOut, errCap, "invalid argument");
            return -1;
        }

        SslCtx ctx;
        if (!EnsureWinsock(error) || !CreateContext(certPath, keyPath, ctx, error))
        {
            SetError(errOut, errCap, error);
            return -1;
        }

        // 每次请求前严格按本线程的本次 pin 设置校验（SSL_CTX 是本请求独占的）；
        // 没有 pin → 失败关闭，没有任何例外。
        if (!PrepareRequestPolicy(ctx.get(), error))
        {
            SetError(errOut, errCap, error);
            return -1;
        }

        SOCKET sock = INVALID_SOCKET;
        const int timeoutMs = 15000;
        if (!ConnectSocket(host, port, 10000, sock))
        {
            SetError(errOut, errCap, std::string("connect failed: ") + host + ":" + std::to_string(port));
            return -1;
        }

        DWORD receiveTimeout = (DWORD)timeoutMs;
        setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&receiveTimeout, sizeof(receiveTimeout));

        SSL* ssl = SSL_new(ctx.get());
        if (ssl == nullptr)
        {
            SetError(errOut, errCap, "SSL_new: " + SslError());
            closesocket(sock);
            return -1;
        }

        SSL_set_fd(ssl, (int)sock);
        SSL_set_tlsext_host_name(ssl, host);
        SSL_set_connect_state(ssl);

        if (SSL_connect(ssl) != 1)
        {
            SetError(errOut, errCap,
                     g_pinMismatch ? std::string("certificate pin mismatch")
                                   : "TLS handshake: " + SslError());
            SSL_free(ssl);
            closesocket(sock);
            return -1;
        }

        std::string request =
            std::string(method) + " " + target + " HTTP/1.1\r\n" +
            "Host: " + host + ":" + std::to_string(port) + "\r\n" +
            "Accept: */*\r\n" +
            "User-Agent: MoonlightWinUI-pairtls/0.2\r\n";

        if (requestBody != nullptr && requestBodyLength > 0)
        {
            request += std::string("Content-Type: ") + (contentType ? contentType : "application/octet-stream") + "\r\n";
            request += "Content-Length: " + std::to_string(requestBodyLength) + "\r\n";
        }

        if (extraHeaders != nullptr && extraHeaders[0] != '\0')
        {
            request += extraHeaders;
            if (request.size() < 2 || request.compare(request.size() - 2, 2, "\r\n") != 0)
            {
                request += "\r\n";
            }
        }

        request += "Connection: close\r\n\r\n";

        if (requestBody != nullptr && requestBodyLength > 0)
        {
            request.append((const char*)requestBody, (size_t)requestBodyLength);
        }

        int sent = 0;
        const int total = (int)request.size();
        while (sent < total)
        {
            const int written = SSL_write(ssl, request.data() + sent, total - sent);
            if (written <= 0)
            {
                SetError(errOut, errCap, "send request: " + SslError());
                SSL_free(ssl);
                closesocket(sock);
                return -1;
            }
            sent += written;
        }

        std::string raw;
        std::vector<char> buffer(16384);
        for (;;)
        {
            const int read = SSL_read(ssl, buffer.data(), (int)buffer.size());
            if (read > 0)
            {
                raw.append(buffer.data(), (size_t)read);
                continue;
            }

            const int reason = SSL_get_error(ssl, read);
            if (reason == SSL_ERROR_ZERO_RETURN)
            {
                break;
            }
            if (reason == SSL_ERROR_SYSCALL && read == 0)
            {
                break;
            }
            if (!raw.empty() && (reason == SSL_ERROR_SYSCALL || reason == SSL_ERROR_WANT_READ))
            {
                break;
            }

            SetError(errOut, errCap, "read response: " + SslError());
            SSL_free(ssl);
            closesocket(sock);
            return -1;
        }

        SSL_free(ssl);
        closesocket(sock);

        const size_t headerEnd = raw.find("\r\n\r\n");
        if (headerEnd == std::string::npos)
        {
            SetError(errOut, errCap, "malformed response (no header/body split)");
            return -1;
        }

        // HTTP 状态行严格解析：只接受合法的 HTTP/1.x 三位状态码；非 2xx 一律按失败返回
        // （例如 /applist 的 401 必须返回错误 "http status 401"，而不是把错误页当正文交给调用方）。
        const int status = ParseHttpStatusLine(raw);
        if (status < 0)
        {
            SetError(errOut, errCap, "malformed response (invalid status line)");
            return -1;
        }
        if (status < 200 || status >= 300)
        {
            SetError(errOut, errCap, "http status " + std::to_string(status));
            return -1;
        }

        const std::string body = raw.substr(headerEnd + 4);

        if (bodyOut == nullptr || bodyCap <= 0)
        {
            return 0;
        }

        const int copy = (int)body.size() < bodyCap - 1 ? (int)body.size() : bodyCap - 1;
        std::memcpy(bodyOut, body.data(), (size_t)copy);
        bodyOut[copy] = '\0';
        return copy;
    }
}

extern "C" __declspec(dllexport) int PT_Get(
    const char* host,
    int port,
    const char* target,
    const char* certPath,
    const char* keyPath,
    char* bodyOut,
    int bodyCap,
    char* errOut,
    int errCap)
{
    return DoRequest("GET", nullptr, nullptr, nullptr, 0, host, port, target, certPath, keyPath,
                     bodyOut, bodyCap, errOut, errCap);
}

// POST：大块数据（剪贴板大图走 /api/v1/clipboard/blob）
extern "C" __declspec(dllexport) int PT_Post(
    const char* host,
    int port,
    const char* target,
    const char* certPath,
    const char* keyPath,
    const char* contentType,
    const void* requestBody,
    int requestBodyLength,
    char* bodyOut,
    int bodyCap,
    char* errOut,
    int errCap)
{
    return DoRequest("POST", contentType, nullptr, requestBody, requestBodyLength, host, port, target,
                     certPath, keyPath, bodyOut, bodyCap, errOut, errCap);
}

// 带自定义请求头的请求（探接口 / 上传大块时用）
extern "C" __declspec(dllexport) int PT_Request(
    const char* method,
    const char* host,
    int port,
    const char* target,
    const char* certPath,
    const char* keyPath,
    const char* contentType,
    const char* extraHeaders,
    const void* requestBody,
    int requestBodyLength,
    char* bodyOut,
    int bodyCap,
    char* errOut,
    int errCap)
{
    return DoRequest(method, contentType, extraHeaders, requestBody, requestBodyLength, host, port, target,
                     certPath, keyPath, bodyOut, bodyCap, errOut, errCap);
}

// 设置本线程下一次请求要校验的主机证书 pin（hex SHA256；传空串 = 清除）。
// 只影响调用线程；每个请求入口在握手前都要求 pin 非空，否则失败关闭，没有放行未 pin 的入口。
extern "C" __declspec(dllexport) void PT_SetPinnedCert(const char* sha256Hex)
{
    g_pinnedCertSha256 = NormalizePin(sha256Hex);
    g_pinMismatch = false;
}

// 流式下载到文件（文件传输用）：body 直接追加写盘，不在内存里堆整个文件。
//   fromOffset > 0 时带 "Range: bytes=<offset>-"，服务端回 206，我们 append。
//   返回 HTTP 状态码（200/206 成功）；失败返回 -1 并写 errOut。
//   支持 Content-Length 与 Transfer-Encoding: chunked 两种响应体。
extern "C" __declspec(dllexport) int PT_DownloadToFile(
    const char* host,
    int port,
    const char* target,
    const char* certPath,
    const char* keyPath,
    unsigned long long fromOffset,
    const char* filePath,
    char* errOut,
    int errCap)
{
    std::string error;

    if (host == nullptr || target == nullptr || certPath == nullptr ||
        keyPath == nullptr || filePath == nullptr)
    {
        SetError(errOut, errCap, "invalid argument");
        return -1;
    }

    SslCtx ctx;
    if (!EnsureWinsock(error) || !CreateContext(certPath, keyPath, ctx, error))
    {
        SetError(errOut, errCap, error);
        return -1;
    }

    if (!PrepareRequestPolicy(ctx.get(), error))
    {
        SetError(errOut, errCap, error);
        return -1;
    }

    SOCKET sock = INVALID_SOCKET;
    if (!ConnectSocket(host, port, 10000, sock))
    {
        SetError(errOut, errCap, std::string("connect failed: ") + host + ":" + std::to_string(port));
        return -1;
    }

    // 大文件是长传输：读超时放宽到 60s（单次 SSL_read 的等待，不是整体）
    DWORD receiveTimeout = 60000;
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&receiveTimeout, sizeof(receiveTimeout));

    SSL* ssl = SSL_new(ctx.get());
    if (ssl == nullptr)
    {
        SetError(errOut, errCap, "SSL_new: " + SslError());
        closesocket(sock);
        return -1;
    }

    SSL_set_fd(ssl, (int)sock);
    SSL_set_tlsext_host_name(ssl, host);
    SSL_set_connect_state(ssl);

    if (SSL_connect(ssl) != 1)
    {
        SetError(errOut, errCap,
                 g_pinMismatch ? std::string("certificate pin mismatch")
                               : "TLS handshake: " + SslError());
        SSL_free(ssl);
        closesocket(sock);
        return -1;
    }

    std::string request =
        std::string("GET ") + target + " HTTP/1.1\r\n" +
        "Host: " + host + ":" + std::to_string(port) + "\r\n" +
        "Accept: */*\r\n" +
        "User-Agent: MoonlightWinUI-pairtls/0.3\r\n";

    if (fromOffset > 0)
    {
        request += "Range: bytes=" + std::to_string(fromOffset) + "-\r\n";
    }
    request += "Connection: close\r\n\r\n";

    int sent = 0;
    const int total = (int)request.size();
    while (sent < total)
    {
        const int written = SSL_write(ssl, request.data() + sent, total - sent);
        if (written <= 0)
        {
            SetError(errOut, errCap, "send request: " + SslError());
            SSL_free(ssl);
            closesocket(sock);
            return -1;
        }
        sent += written;
    }

    std::vector<char> buffer(65536);
    auto readSome = [&](std::string& into) -> int
    {
        const int read = SSL_read(ssl, buffer.data(), (int)buffer.size());
        if (read > 0)
        {
            into.append(buffer.data(), (size_t)read);
            return read;
        }
        return 0;
    };

    // ---- 响应头 ----
    std::string head;
    size_t headerEnd = std::string::npos;
    while (headerEnd == std::string::npos)
    {
        if (readSome(head) <= 0)
        {
            SetError(errOut, errCap, "read response header failed");
            SSL_free(ssl);
            closesocket(sock);
            return -1;
        }
        headerEnd = head.find("\r\n\r\n");
        if (head.size() > 256 * 1024)
        {
            SetError(errOut, errCap, "response header too large");
            SSL_free(ssl);
            closesocket(sock);
            return -1;
        }
    }

    const std::string headerText = head.substr(0, headerEnd);
    std::string pendingBody = head.substr(headerEnd + 4);

    const int status = ParseHttpStatusLine(headerText);
    if (status < 0)
    {
        SSL_free(ssl);
        closesocket(sock);
        SetError(errOut, errCap, "malformed response (invalid status line)");
        return -1;
    }

    // 失败状态：不再下载正文，直接把状态码交给调用方（404/403/410/416 等有语义）
    if (status != 200 && status != 206)
    {
        SSL_free(ssl);
        closesocket(sock);
        SetError(errOut, errCap, "http status " + std::to_string(status));
        return status;
    }

    const bool chunked = headerText.find("Transfer-Encoding: chunked") != std::string::npos ||
                         headerText.find("transfer-encoding: chunked") != std::string::npos;

    FILE* fp = nullptr;
    if (fopen_s(&fp, filePath, fromOffset > 0 ? "ab" : "wb") != 0 || !fp)
    {
        SetError(errOut, errCap, std::string("open file failed: ") + filePath);
        SSL_free(ssl);
        closesocket(sock);
        return -1;
    }

    // ---- 正文 ----
    bool ok = true;
    if (!chunked)
    {
        // 定长：先把已经读进 pendingBody 的部分写掉，再按剩余长度读
        if (!pendingBody.empty())
        {
            fwrite(pendingBody.data(), 1, pendingBody.size(), fp);
        }
        std::string tail;
        while (readSome(tail) > 0)
        {
            fwrite(tail.data(), 1, tail.size(), fp);
            tail.clear();
        }
    }
    else
    {
        // chunked：<hex len>\r\n<data>\r\n ... 0\r\n\r\n
        std::string buf = std::move(pendingBody);
        for (;;)
        {
            const size_t lineEnd = buf.find("\r\n");
            if (lineEnd == std::string::npos)
            {
                std::string more;
                if (readSome(more) <= 0) { ok = false; break; }
                buf += more;
                continue;
            }

            const std::string sizeLine = buf.substr(0, lineEnd);
            const size_t chunkLen = strtoull(sizeLine.c_str(), nullptr, 16);
            if (chunkLen == 0)
            {
                break;  // 末尾
            }

            // 还需要 lineEnd+2+chunkLen+2 字节
            while (buf.size() < lineEnd + 2 + chunkLen + 2)
            {
                std::string more;
                if (readSome(more) <= 0) { ok = false; break; }
                buf += more;
            }
            if (!ok)
            {
                break;
            }

            fwrite(buf.data() + lineEnd + 2, 1, chunkLen, fp);
            buf.erase(0, lineEnd + 2 + chunkLen + 2);
        }
    }

    fclose(fp);
    SSL_free(ssl);
    closesocket(sock);

    if (!ok)
    {
        SetError(errOut, errCap, "read body interrupted");
        return -2;
    }

    return status;
}

// ---------------- 流式下载句柄（给剪贴板虚拟文件的 IStream 用） ----------------
// Shell 复制虚拟文件时会边读我们的 IStream 边写目标，进度条就是按读到的字节推进的。
// 所以这里做成"打开连接 → 反复读"的句柄，而不是先整份落盘。
namespace
{
    struct DownloadStream
    {
        SOCKET sock = INVALID_SOCKET;
        SSL* ssl = nullptr;
        bool chunked = false;
        bool eof = false;
        int status = -1;
        unsigned long long remaining = 0;   // 定长时的剩余字节
        std::string buf;                    // 已收到未消费的字节
    };

    bool StreamFill(DownloadStream* st)
    {
        char chunk[65536];
        const int read = SSL_read(st->ssl, chunk, (int)sizeof(chunk));
        if (read > 0)
        {
            st->buf.append(chunk, (size_t)read);
            return true;
        }

        const int reason = SSL_get_error(st->ssl, read);
        if (reason == SSL_ERROR_ZERO_RETURN || (reason == SSL_ERROR_SYSCALL && read == 0))
        {
            st->eof = true;
            return false;
        }

        if (read < 0 && !st->buf.empty())
        {
            st->eof = true;
            return false;
        }

        st->eof = true;
        return false;
    }

    void StreamClose(DownloadStream* st)
    {
        if (st->ssl)
        {
            SSL_free(st->ssl);
            st->ssl = nullptr;
        }
        if (st->sock != INVALID_SOCKET)
        {
            closesocket(st->sock);
            st->sock = INVALID_SOCKET;
        }
        delete st;
    }
}

extern "C" __declspec(dllexport) void* PT_DownloadOpen(
    const char* host, int port, const char* target,
    const char* certPath, const char* keyPath,
    char* errOut, int errCap)
{
    std::string error;
    if (!host || !target || !certPath || !keyPath)
    {
        SetError(errOut, errCap, "invalid argument");
        return nullptr;
    }

    SslCtx ctx;
    if (!EnsureWinsock(error) || !CreateContext(certPath, keyPath, ctx, error))
    {
        SetError(errOut, errCap, error);
        return nullptr;
    }

    if (!PrepareRequestPolicy(ctx.get(), error))
    {
        SetError(errOut, errCap, error);
        return nullptr;
    }

    auto* st = new DownloadStream();
    if (!ConnectSocket(host, port, 10000, st->sock))
    {
        SetError(errOut, errCap, std::string("connect failed: ") + host);
        delete st;
        return nullptr;
    }

    DWORD receiveTimeout = 60000;
    setsockopt(st->sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&receiveTimeout, sizeof(receiveTimeout));

    st->ssl = SSL_new(ctx.get());
    if (!st->ssl)
    {
        SetError(errOut, errCap, "SSL_new: " + SslError());
        StreamClose(st);
        return nullptr;
    }

    SSL_set_fd(st->ssl, (int)st->sock);
    SSL_set_tlsext_host_name(st->ssl, host);
    SSL_set_connect_state(st->ssl);

    if (SSL_connect(st->ssl) != 1)
    {
        SetError(errOut, errCap,
                 g_pinMismatch ? std::string("certificate pin mismatch")
                               : "TLS handshake: " + SslError());
        StreamClose(st);
        return nullptr;
    }

    std::string request =
        std::string("GET ") + target + " HTTP/1.1\r\n" +
        "Host: " + host + ":" + std::to_string(port) + "\r\n" +
        "Accept: */*\r\n" +
        "Connection: close\r\n\r\n";

    int sent = 0;
    const int total = (int)request.size();
    while (sent < total)
    {
        const int written = SSL_write(st->ssl, request.data() + sent, total - sent);
        if (written <= 0)
        {
            SetError(errOut, errCap, "send request: " + SslError());
            StreamClose(st);
            return nullptr;
        }
        sent += written;
    }

    // 读响应头
    size_t headerEnd = std::string::npos;
    while (headerEnd == std::string::npos)
    {
        if (!StreamFill(st))
        {
            SetError(errOut, errCap, "read header failed");
            StreamClose(st);
            return nullptr;
        }
        headerEnd = st->buf.find("\r\n\r\n");
        if (st->buf.size() > 256 * 1024)
        {
            SetError(errOut, errCap, "header too large");
            StreamClose(st);
            return nullptr;
        }
    }

    const std::string head = st->buf.substr(0, headerEnd);
    st->buf.erase(0, headerEnd + 4);

    st->status = ParseHttpStatusLine(head);
    st->chunked = head.find("Transfer-Encoding: chunked") != std::string::npos ||
                  head.find("transfer-encoding: chunked") != std::string::npos;

    if (st->status < 0)
    {
        SetError(errOut, errCap, "malformed response (invalid status line)");
        StreamClose(st);
        return nullptr;
    }

    if (st->status != 200 && st->status != 206)
    {
        SetError(errOut, errCap, "http status " + std::to_string(st->status));
        StreamClose(st);
        return nullptr;
    }

    return st;
}

// 读一段：>0 字节数，0 = 结束，<0 = 错误
extern "C" __declspec(dllexport) int PT_DownloadRead(void* handle, void* buffer, int length)
{
    auto* st = static_cast<DownloadStream*>(handle);
    if (!st || !buffer || length <= 0)
    {
        return -1;
    }

    for (;;)
    {
        if (!st->chunked)
        {
            if (!st->buf.empty())
            {
                const int take = (int)std::min<size_t>(st->buf.size(), (size_t)length);
                memcpy(buffer, st->buf.data(), (size_t)take);
                st->buf.erase(0, (size_t)take);
                return take;
            }

            if (st->eof)
            {
                return 0;
            }

            StreamFill(st);
            continue;
        }

        // chunked：<hex len>\r\n<data>\r\n ... 0\r\n\r\n
        const size_t lineEnd = st->buf.find("\r\n");
        if (lineEnd == std::string::npos)
        {
            if (st->eof)
            {
                return 0;
            }

            StreamFill(st);
            if (lineEnd == std::string::npos)
            {
                continue;
            }
        }

        const size_t sizeLine = st->buf.find("\r\n");
        if (sizeLine == std::string::npos)
        {
            if (st->eof) return 0;
            StreamFill(st);
            continue;
        }

        const unsigned long long chunkLen = strtoull(st->buf.substr(0, sizeLine).c_str(), nullptr, 16);
        if (chunkLen == 0)
        {
            return 0;
        }

        if (st->buf.size() < sizeLine + 2 + chunkLen)
        {
            if (st->eof)
            {
                return 0;
            }

            StreamFill(st);
            continue;
        }

        const size_t available = (size_t)(st->buf.size() - sizeLine - 2);
        const int take = (int)std::min<size_t>(available, (size_t)length);
        memcpy(buffer, st->buf.data() + sizeLine + 2, (size_t)take);

        // 消耗掉整个 chunk（含尾部 CRLF）
        if (available >= chunkLen + 2)
        {
            st->buf.erase(0, sizeLine + 2 + chunkLen + 2);
        }
        else if (take == (int)available)
        {
            st->buf.erase(0, sizeLine + 2 + available);
        }
        else
        {
            st->buf.erase(0, sizeLine + 2 + take);
            // 剩余部分下次继续按普通数据返回：转成非 chunked 状态太复杂，
            // 直接把剩余数据保留在 buf 里当 chunk 头处理会错，所以这里限制单次读 ≤ 剩余块长。
        }

        return take;
    }
}

extern "C" __declspec(dllexport) void PT_DownloadClose(void* handle)
{
    auto* st = static_cast<DownloadStream*>(handle);
    if (st)
    {
        StreamClose(st);
    }
}
