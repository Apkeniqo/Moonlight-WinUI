using System;
using System.Runtime.InteropServices;
using System.Text;

namespace MoonlightWinUI;

/// <summary>
/// pairtls.dll（OpenSSL）薄封装：带客户端证书的 HTTPS GET。
/// 不经过 Windows 证书库，所以应用以低完整性运行时也能用（见 PROGRESS §6）。
/// </summary>
internal static class NativeTls
{
    private const string Dll = "pairtls.dll";

    /// <summary>设置当前线程下一次原生请求要校验的主机证书 pin（hex SHA256；空串 = 清除）。
    /// 只影响调用线程；每个请求入口在握手前都要求 pin 非空，否则失败关闭，没有任何放行未 pin 的入口。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern void PT_SetPinnedCert(string sha256Hex);

    /// <summary>
    /// 按「HTTPS 端口 + 5」= hosts.json 里记录的 HTTP 端口，精确查该主机自己的服务器证书指纹。
    /// 不做端口 ±5 的宽松兜底：查不到就返回空串，由调用方按"缺 pin 失败关闭"处理。
    /// </summary>
    private static string ResolveHostPin(string host, int port)
    {
        try
        {
            var hosts = HostStore.Load();
            var fp = HostStore.GetServerCertFingerprint(hosts, host, port + 5);
            return fp ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 本次同步请求开始前的唯一入口：把本次 pin 严格写入当前线程，返回结束后必须调用的复位动作。
    /// expectedPin == null：按 HTTPS 端口 + 5 精确查 hosts.json；查不到 → 空 pin → 原生按缺 pin 失败关闭。
    /// expectedPin 非空：仅本次请求严格校验该指纹，不读/不写 hosts.json，也不写 HostStore 的全局覆盖。
    /// expectedPin == ""（显式空串）：不放开、不跳过校验；空 pin 同样失败关闭（原生报缺 pin）。
    /// 复位动作把线程 pin 清空，expectedPin 不会残留到同线程的下一次请求。
    /// </summary>
    private static Action BeginRequestPolicy(string host, int port, string? expectedPin)
    {
        var pin = expectedPin ?? ResolveHostPin(host, port);
        PT_SetPinnedCert(pin);
        return ClearRequestPolicy;
    }

    private static void ClearRequestPolicy()
    {
        try
        {
            PT_SetPinnedCert(string.Empty);
        }
        catch
        {
        }
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int PT_Get(
        string host, int port, string target, string certPath, string keyPath,
        byte[] bodyOut, int bodyCap, byte[] errOut, int errCap);

    /// <summary>图片等二进制响应：缓冲区给到 4 MB（实测封面最大约 2 MB）。</summary>
    public static bool TryGetBytes(
        string host, int port, string target, string certPath, string keyPath,
        out byte[] body, out string error)
    {
        body = Array.Empty<byte>();
        error = string.Empty;

        try
        {
            var buffer = new byte[4 * 1024 * 1024];
            var errorBuffer = new byte[1024];
            var finishPolicy = BeginRequestPolicy(host, port, null);
            int length;
            try
            {
                length = PT_Get(host, port, target, certPath, keyPath,
                    buffer, buffer.Length, errorBuffer, errorBuffer.Length);
            }
            finally
            {
                finishPolicy();
            }

            if (length < 0)
            {
                error = Encoding.UTF8.GetString(errorBuffer).TrimEnd('\0');
                return false;
            }

            body = new byte[length];
            Buffer.BlockCopy(buffer, 0, body, 0, length);
            return true;
        }
        catch (DllNotFoundException)
        {
            error = "pairtls.dll 缺失";
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            error = "pairtls.dll 版本过旧（没有 PT_Get）";
            return false;
        }
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int PT_Request(
        string method, string host, int port, string target, string certPath, string keyPath,
        string? contentType, string? extraHeaders, byte[]? body, int bodyLength,
        byte[] bodyOut, int bodyCap, byte[] errOut, int errCap);

    /// <summary>
    /// 上传剪贴板大块：POST /api/v1/clipboard/blob，头 X-Clipboard-Mime，正文是原始字节。
    /// 主机返回 {"expires_in":60,"id":"&lt;uuid&gt;","size":N}，取 id 给控制流的 kind=3 引用用。
    /// </summary>
    public static bool TryUploadBlob(
        string host, int port, string mime, byte[] data,
        string certPath, string keyPath, out string id, out string error)
    {
        id = string.Empty;
        error = string.Empty;

        try
        {
            var buffer = new byte[16 * 1024];
            var errorBuffer = new byte[1024];
            var finishPolicy = BeginRequestPolicy(host, port, null);
            int length;
            try
            {
                length = PT_Request("POST", host, port, "/api/v1/clipboard/blob", certPath, keyPath,
                    mime, $"X-Clipboard-Mime: {mime}\r\n", data, data.Length,
                    buffer, buffer.Length, errorBuffer, errorBuffer.Length);
            }
            finally
            {
                finishPolicy();
            }

            if (length < 0)
            {
                error = Encoding.UTF8.GetString(errorBuffer).TrimEnd('\0');
                return false;
            }

            var json = Encoding.UTF8.GetString(buffer, 0, length);
            id = ExtractJsonString(json, "id");
            if (string.IsNullOrEmpty(id))
            {
                error = "响应里没有 id：" + json;
                return false;
            }

            return true;
        }
        catch (DllNotFoundException)
        {
            error = "pairtls.dll 缺失";
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            error = "pairtls.dll 版本过旧（没有 PT_Request）";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>下载剪贴板大块：GET /api/v1/clipboard/blob/&lt;id&gt;（缓冲区给到 32 MB）。</summary>
    public static bool TryDownloadBlob(
        string host, int port, string id,
        string certPath, string keyPath, out byte[] body, out string error)
    {
        body = Array.Empty<byte>();
        error = string.Empty;

        try
        {
            var buffer = new byte[32 * 1024 * 1024];
            var errorBuffer = new byte[1024];
            var finishPolicy = BeginRequestPolicy(host, port, null);
            int length;
            try
            {
                length = PT_Get(host, port, "/api/v1/clipboard/blob/" + id, certPath, keyPath,
                    buffer, buffer.Length, errorBuffer, errorBuffer.Length);
            }
            finally
            {
                finishPolicy();
            }

            if (length < 0)
            {
                error = Encoding.UTF8.GetString(errorBuffer).TrimEnd('\0');
                return false;
            }

            body = new byte[length];
            Buffer.BlockCopy(buffer, 0, body, 0, length);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>从简单 JSON 里取一个字符串字段（够用，不引额外依赖）。</summary>
    public static string ExtractJsonString(string json, string key)
    {
        var marker = "\"" + key + "\":\"";
        var start = json.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += marker.Length;
        var end = json.IndexOf('"', start);
        return end > start ? json.Substring(start, end - start) : string.Empty;
    }
    /// <summary>
    /// 带客户端证书的 HTTPS POST（JSON 正文）。用于 /display-scale 这类需要写操作的主机接口。
    /// </summary>
    public static bool TryPostJson(
        string host, int port, string target, string json,
        string certPath, string keyPath, out string body, out string error)
    {
        body = string.Empty;
        error = string.Empty;

        try
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var buffer = new byte[64 * 1024];
            var errorBuffer = new byte[1024];
            var finishPolicy = BeginRequestPolicy(host, port, null);
            int length;
            try
            {
                length = PT_Request("POST", host, port, target, certPath, keyPath,
                    "application/json; charset=utf-8", "Content-Type: application/json\r\n",
                    payload, payload.Length, buffer, buffer.Length, errorBuffer, errorBuffer.Length);
            }
            finally
            {
                finishPolicy();
            }

            if (length < 0)
            {
                error = Encoding.UTF8.GetString(errorBuffer).TrimEnd('\0');
                return false;
            }

            body = Encoding.UTF8.GetString(buffer, 0, length);
            return true;
        }
        catch (DllNotFoundException)
        {
            error = "pairtls.dll 缺失";
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            error = "pairtls.dll 版本过旧（没有 PT_Request）";
            return false;
        }
    }

    /// <summary>
    /// 回答主机的分块请求（客户端→主机方向的文件传输）：
    /// <c>POST /api/v1/file-transfer/chunk/&lt;ticket&gt;</c>，body 是从 offset 起的字节。
    /// 读不到文件时用空 body + <c>X-File-Transfer-Error</c> 头告知主机。
    /// </summary>
    public static bool TryPostChunk(
        string host, int port, string ticket, byte[] body, string? errorWord, out string error)
    {
        error = string.Empty;

        try
        {
            var route = "/api/v1/file-transfer/chunk/" + ticket;
            var headers = errorWord is { Length: > 0 }
                ? "X-File-Transfer-Error: " + errorWord + "\r\n"
                : null;

            var buffer = new byte[4096];
            var errorBuffer = new byte[1024];
            var finishPolicy = BeginRequestPolicy(host, port, null);
            int length;
            try
            {
                length = PT_Request("POST", host, port, route, CredStore.CrtPath, CredStore.KeyPath,
                    body.Length > 0 ? "application/octet-stream" : null, headers,
                    body.Length > 0 ? body : null, body.Length, buffer, buffer.Length,
                    errorBuffer, errorBuffer.Length);
            }
            finally
            {
                finishPolicy();
            }

            if (length < 0)
            {
                error = Encoding.UTF8.GetString(errorBuffer).TrimEnd('\0');
                return false;
            }

            return true;
        }
        catch (DllNotFoundException)
        {
            error = "pairtls.dll 缺失";
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            error = "pairtls.dll 版本过旧（没有 PT_Request）";
            return false;
        }
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern IntPtr PT_DownloadOpen(
        string host, int port, string target, string certPath, string keyPath,
        byte[] errOut, int errCap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int PT_DownloadRead(IntPtr handle, byte[] buffer, int length);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void PT_DownloadClose(IntPtr handle);

    /// <summary>打开一个流式下载（剪贴板虚拟文件的 IStream 用）。失败返回 IntPtr.Zero。</summary>
    public static IntPtr DownloadOpen(
        string host, int port, string target, string certPath, string keyPath, out string error)
    {
        error = string.Empty;
        var errorBuffer = new byte[1024];

        try
        {
            var finishPolicy = BeginRequestPolicy(host, port, null);
            IntPtr handle;
            try
            {
                handle = PT_DownloadOpen(host, port, target, certPath, keyPath,
                    errorBuffer, errorBuffer.Length);
            }
            finally
            {
                finishPolicy();
            }

            if (handle == IntPtr.Zero)
            {
                error = Encoding.UTF8.GetString(errorBuffer).TrimEnd('\0');
            }

            return handle;
        }
        catch (DllNotFoundException)
        {
            error = "pairtls.dll 缺失";
            return IntPtr.Zero;
        }
        catch (EntryPointNotFoundException)
        {
            error = "pairtls.dll 版本过旧（没有 PT_DownloadOpen）";
            return IntPtr.Zero;
        }
    }

    public static int DownloadRead(IntPtr handle, byte[] buffer, int length)
    {
        try
        {
            return PT_DownloadRead(handle, buffer, length);
        }
        catch
        {
            return -1;
        }
    }

    public static void DownloadClose(IntPtr handle)
    {
        try
        {
            if (handle != IntPtr.Zero)
            {
                PT_DownloadClose(handle);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 带客户端证书的 HTTPS GET。
    /// <paramref name="expectedPin"/> 只作用于本次请求、只作用于当前线程，不读写 hosts.json：
    ///   - null（默认）：按 HTTPS 端口 + 5 精确查 hosts.json 的 HTTP pin，查不到失败关闭；
    ///   - 非空：严格校验该服务器证书指纹，不匹配返回 "certificate pin mismatch"；
    ///   - 空串：不放开未 pin；同样按缺 pin 失败关闭（没有任何绕过校验的入口）。
    /// 配对阶段 5 必须传入已验证的服务器证书 SHA-256 小写 hex。
    /// HTTP 非 2xx 返回 false，error = "http status &lt;code&gt;"（如 "http status 401"）。
    /// </summary>
    public static bool TryGet(
        string host, int port, string target, string certPath, string keyPath,
        out string body, out string error, string? expectedPin = null)
    {
        body = string.Empty;
        error = string.Empty;

        try
        {
            var bodyBuffer = new byte[64 * 1024];
            var errorBuffer = new byte[1024];
            var finishPolicy = BeginRequestPolicy(host, port, expectedPin);
            int length;
            try
            {
                length = PT_Get(host, port, target, certPath, keyPath,
                    bodyBuffer, bodyBuffer.Length, errorBuffer, errorBuffer.Length);
            }
            finally
            {
                finishPolicy();
            }

            if (length < 0)
            {
                error = Encoding.UTF8.GetString(errorBuffer).TrimEnd('\0');
                return false;
            }

            body = Encoding.UTF8.GetString(bodyBuffer, 0, length);
            return true;
        }
        catch (DllNotFoundException)
        {
            error = "pairtls.dll 缺失";
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            error = "pairtls.dll 版本过旧（没有 PT_Get）";
            return false;
        }
    }


}