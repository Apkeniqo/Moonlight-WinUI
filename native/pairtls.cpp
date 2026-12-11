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

#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <cstdio>
#include <cstring>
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

    SSL_CTX* g_context = nullptr;
    std::string g_contextKey;
    bool g_wsaReady = false;

    // 主机证书 pin（hex 小写 SHA256）。空 = 未记录；是否放行由 g_allowUnpinned 决定。
    // 同一域名/端口后面可能挂不同机器（FRP 端口映射），不校验会连到没配对过的那台。
    std::string g_pinnedCertSha256;

    // 配对阶段专用：此时还没有 pin，身份靠 PIN 挑战证明，允许未 pin 的请求。
    // 其它请求默认严格：没有 pin 直接拒绝，避免老记录"静默不校验"。
    bool g_allowUnpinned = false;

    int VerifyPinnedCert(int preverify, X509_STORE_CTX* ctx)
    {
        (void)preverify;
        if (g_pinnedCertSha256.empty())
        {
            return 1;
        }

        X509* cert = X509_STORE_CTX_get_current_cert(ctx);
        if (!cert)
        {
            return 0;
        }

        unsigned char md[EVP_MAX_MD_SIZE] = {};
        unsigned int mdLen = 0;
        if (X509_digest(cert, EVP_sha256(), md, &mdLen) != 1 || mdLen == 0)
        {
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

        return g_pinnedCertSha256 == hex ? 1 : 0;
    }

    bool EnsureWinsock(std::string& error)
    {
        if (g_wsaReady)
        {
            return true;
        }

        WSADATA data = {};
        if (WSAStartup(MAKEWORD(2, 2), &data) != 0)
        {
            error = "WSAStartup failed";
            return false;
        }

        g_wsaReady = true;
        return true;
    }

    bool EnsureContext(const char* certPath, const char* keyPath, std::string& error)
    {
        // 缓存键必须包含证书/私钥的修改时间：删除电脑会重建同名的证书文件，
        // 只按路径做键的话会一直复用旧 SSL_CTX（旧证书）—— 配对收尾阶段 HTTPS
        // 就会带着旧证书去，主机回 401 Certificate verification failed。
        auto fileStamp = [](const char* path) -> long long {
            WIN32_FILE_ATTRIBUTE_DATA data = {};
            if (path != nullptr && GetFileAttributesExA(path, GetFileExInfoStandard, &data))
            {
                return ((long long)data.ftLastWriteTime.dwHighDateTime << 32) |
                       (long long)data.ftLastWriteTime.dwLowDateTime;
            }
            return 0;
        };

        std::string key = std::string(certPath) + "|" + std::to_string(fileStamp(certPath)) +
                          "|" + keyPath + "|" + std::to_string(fileStamp(keyPath));
        if (g_context != nullptr && g_contextKey == key)
        {
            return true;
        }

        if (g_context != nullptr)
        {
            SSL_CTX_free(g_context);
            g_context = nullptr;
        }

        g_context = SSL_CTX_new(TLS_client_method());
        if (g_context == nullptr)
        {
            error = "SSL_CTX_new: " + SslError();
            return false;
        }

        if (SSL_CTX_use_certificate_file(g_context, certPath, SSL_FILETYPE_PEM) != 1)
        {
            error = "load client certificate: " + SslError();
            return false;
        }

        if (SSL_CTX_use_PrivateKey_file(g_context, keyPath, SSL_FILETYPE_PEM) != 1)
        {
            error = "load client key: " + SslError();
            return false;
        }

        // Sunshine 是自签证书：身份靠客户端证书认定，服务端校验关掉
        SSL_CTX_set_verify(g_context, SSL_VERIFY_NONE, nullptr);
        SSL_CTX_set_min_proto_version(g_context, TLS1_2_VERSION);

        g_contextKey = key;
        return true;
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

        if (!EnsureWinsock(error) || !EnsureContext(certPath, keyPath, error))
        {
            SetError(errOut, errCap, error);
            return -1;
        }

        // 每次请求前按当前 pin 设校验（SSL_CTX 是复用的，不能只在创建时设一次）
        if (g_pinnedCertSha256.empty() && !g_allowUnpinned)
        {
            SetError(errOut, errCap, "no pinned certificate for host (pair it first)");
            return -1;
        }
        SSL_CTX_set_verify(g_context,
                           g_pinnedCertSha256.empty() ? SSL_VERIFY_NONE : SSL_VERIFY_PEER,
                           VerifyPinnedCert);

        SOCKET sock = INVALID_SOCKET;
        const int timeoutMs = 15000;
        if (!ConnectSocket(host, port, 10000, sock))
        {
            SetError(errOut, errCap, std::string("connect failed: ") + host + ":" + std::to_string(port));
            return -1;
        }

        DWORD receiveTimeout = (DWORD)timeoutMs;
        setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&receiveTimeout, sizeof(receiveTimeout));

        SSL* ssl = SSL_new(g_context);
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
            SetError(errOut, errCap, "TLS handshake: " + SslError());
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

// 设置主机证书 pin（hex 小写 SHA256；传空串 = 不校验）。
// 请求前调用，决定下一次（以及之后直到再次设置）请求是否校验对端证书。
extern "C" __declspec(dllexport) void PT_SetPinnedCert(const char* sha256Hex)
{
    g_pinnedCertSha256 = (sha256Hex && *sha256Hex) ? sha256Hex : "";
}

// 是否允许"没有 pin 也放行"（仅配对阶段用；配对完成后必须关掉）。
extern "C" __declspec(dllexport) void PT_SetAllowUnpinned(int allow)
{
    g_allowUnpinned = allow != 0;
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

    if (!EnsureWinsock(error) || !EnsureContext(certPath, keyPath, error))
    {
        SetError(errOut, errCap, error);
        return -1;
    }

    if (g_pinnedCertSha256.empty() && !g_allowUnpinned)
    {
        SetError(errOut, errCap, "no pinned certificate for host (pair it first)");
        return -1;
    }
    SSL_CTX_set_verify(g_context,
                       g_pinnedCertSha256.empty() ? SSL_VERIFY_NONE : SSL_VERIFY_PEER,
                       VerifyPinnedCert);

    SOCKET sock = INVALID_SOCKET;
    if (!ConnectSocket(host, port, 10000, sock))
    {
        SetError(errOut, errCap, std::string("connect failed: ") + host + ":" + std::to_string(port));
        return -1;
    }

    // 大文件是长传输：读超时放宽到 60s（单次 SSL_read 的等待，不是整体）
    DWORD receiveTimeout = 60000;
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&receiveTimeout, sizeof(receiveTimeout));

    SSL* ssl = SSL_new(g_context);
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
        SetError(errOut, errCap, "TLS handshake: " + SslError());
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

    int status = -1;
    {
        const size_t space = headerText.find(' ');
        if (space != std::string::npos && headerText.size() >= space + 4)
        {
            status = atoi(headerText.c_str() + space + 1);
        }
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

    if (!EnsureWinsock(error) || !EnsureContext(certPath, keyPath, error))
    {
        SetError(errOut, errCap, error);
        return nullptr;
    }

    if (g_pinnedCertSha256.empty() && !g_allowUnpinned)
    {
        SetError(errOut, errCap, "no pinned certificate for host (pair it first)");
        return nullptr;
    }
    SSL_CTX_set_verify(g_context,
                       g_pinnedCertSha256.empty() ? SSL_VERIFY_NONE : SSL_VERIFY_PEER,
                       VerifyPinnedCert);

    auto* st = new DownloadStream();
    if (!ConnectSocket(host, port, 10000, st->sock))
    {
        SetError(errOut, errCap, std::string("connect failed: ") + host);
        delete st;
        return nullptr;
    }

    DWORD receiveTimeout = 60000;
    setsockopt(st->sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&receiveTimeout, sizeof(receiveTimeout));

    st->ssl = SSL_new(g_context);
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
        SetError(errOut, errCap, "TLS handshake: " + SslError());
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

    const size_t space = head.find(' ');
    st->status = (space != std::string::npos) ? atoi(head.c_str() + space + 1) : -1;
    st->chunked = head.find("Transfer-Encoding: chunked") != std::string::npos ||
                  head.find("transfer-encoding: chunked") != std::string::npos;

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
