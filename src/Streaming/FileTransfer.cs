using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MoonlightWinUI;

/// <summary>
/// 主机通过剪贴板帧（kind=4）推来的文件 offer。
/// 协议见 foundation-sunshine <c>src/file_transfer/file_transfer.h</c>：
/// <code>
/// {"version":2,"id":"&lt;64 hex&gt;","type":"file"|"files","source":"clipboard"|"send",
///  "total_size":N,"expires_in":3600,
///  "files":[{"path":"rel/path","size":N,"dir":false,"mtime":0}, ...]}
/// </code>
/// 单文件 offer 额外带 <c>name/size/mime/download_url</c>。文件本身在粘贴时才拉取：
/// <c>GET /api/v1/file-transfer/&lt;id&gt;/&lt;index&gt;</c>（配对客户端证书，支持 Range）。
/// </summary>
internal sealed class FileTransferOffer
{
    public sealed class Entry
    {
        public string Path { get; init; } = string.Empty;
        public long Size { get; init; }
        public bool Dir { get; init; }
    }

    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public long TotalSize { get; init; }
    public List<Entry> Files { get; init; } = new();

    public int FileCount => Files.Count(f => !f.Dir);

    public string Label =>
        FileCount == 1
            ? Files.FirstOrDefault(f => !f.Dir)?.Path ?? "1 个文件"
            : $"{FileCount} 个文件";
}

/// <summary>主机推来的文件：解析 offer、落盘下载。</summary>
internal static class FileTransfer
{
    /// <summary>接收目录默认落在「下载」下，和浏览器的行为一致。</summary>
    public static string RootDir
    {
        get
        {
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (!Directory.Exists(downloads))
            {
                downloads = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }

            return Path.Combine(downloads, "Moonlight For PC");
        }
    }

    public static bool TryParseOffer(string json, out FileTransferOffer offer, out string error)
    {
        offer = new FileTransferOffer();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "空 offer";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "offer 不是对象";
                return false;
            }

            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
            if (id.Length != 64 || !id.All(Uri.IsHexDigit))
            {
                error = "offer id 非法";
                return false;
            }

            var entries = new List<FileTransferOffer.Entry>();
            if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesEl.EnumerateArray())
                {
                    var rel = item.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty;
                    if (rel.Length == 0)
                    {
                        continue;
                    }

                    entries.Add(new FileTransferOffer.Entry
                    {
                        Path = rel,
                        Size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0,
                        Dir = item.TryGetProperty("dir", out var d) && d.ValueKind == JsonValueKind.True,
                    });
                }
            }

            // 旧版单文件 offer：只有 name/size/download_url，没有 files 数组
            if (entries.Count == 0 && root.TryGetProperty("name", out var nameEl))
            {
                var name = nameEl.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    entries.Add(new FileTransferOffer.Entry
                    {
                        Path = name,
                        Size = root.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var szv) ? szv : 0,
                    });
                }
            }

            if (entries.Count == 0)
            {
                error = "offer 里没有文件";
                return false;
            }

            offer = new FileTransferOffer
            {
                Id = id,
                Type = root.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                Source = root.TryGetProperty("source", out var src) ? src.GetString() ?? string.Empty : string.Empty,
                TotalSize = root.TryGetProperty("total_size", out var ts) && ts.TryGetInt64(out var tsv) ? tsv : 0,
                Files = entries,
            };
            return true;
        }
        catch (JsonException ex)
        {
            error = "offer JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>建一个不重名的接收目录（主机名 + 时间戳）。</summary>
    public static string CreateTargetDir(string hostLabel)
    {
        var safe = SanitizeSegment(hostLabel, 40);
        if (safe.Length == 0)
        {
            safe = "host";
        }

        var root = RootDir;
        var name = $"{safe}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var dir = Path.Combine(root, name);
        var i = 2;
        while (Directory.Exists(dir))
        {
            dir = Path.Combine(root, $"{name}-{i++}");
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    public sealed record DownloadResult(bool Success, int SavedFiles, long SavedBytes, string Message);

    /// <summary>
    /// 顺序下载 offer 里的所有文件到 <paramref name="targetDir"/>。
    /// 每个文件先写 <c>.part</c>，完成后改名；中断后再来会按已有长度续传。
    /// </summary>
    public static async Task<DownloadResult> DownloadAsync(
        FileTransferOffer offer,
        string host,
        int httpsPort,
        string targetDir,
        Action<string>? progress,
        CancellationToken cancel = default)
    {
        var cert = CredStore.CrtPath;
        var key = CredStore.KeyPath;
        if (!File.Exists(cert) || !File.Exists(key))
        {
            return new DownloadResult(false, 0, 0, "缺少客户端证书，请重新配对");
        }

        var savedFiles = 0;
        var savedBytes = 0L;

        Directory.CreateDirectory(targetDir);

        for (var index = 0; index < offer.Files.Count; index++)
        {
            cancel.ThrowIfCancellationRequested();

            var entry = offer.Files[index];
            var rel = SafeRelativePath(entry.Path);
            if (rel.Length == 0)
            {
                continue;
            }

            var dest = Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));

            if (entry.Dir)
            {
                Directory.CreateDirectory(dest);
                continue;
            }

            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            progress?.Invoke($"正在接收 {rel}（{index + 1}/{offer.Files.Count}）");

            var part = dest + ".part";
            var startOffset = File.Exists(part) ? (ulong)new FileInfo(part).Length : 0UL;

            var route = $"/api/v1/file-transfer/{offer.Id}/{index}";
            var status = await Task.Run(
                () =>
                {
                    var rc = NativeTls.DownloadToFile(host, httpsPort, route, cert, key, startOffset, part, out var err);
                    return (Status: rc, Error: err);
                },
                cancel).ConfigureAwait(false);

            // 服务端不支持 Range（回 200）时是整份重发，必须截断重来，不能追加
            if (status.Status == 200 && startOffset > 0)
            {
                TryDelete(part);
                status = await Task.Run(
                    () =>
                    {
                        var rc = NativeTls.DownloadToFile(host, httpsPort, route, cert, key, 0, part, out var err2);
                        return (Status: rc, Error: err2);
                    },
                    cancel).ConfigureAwait(false);
            }

            if (status.Status != 200 && status.Status != 206)
            {
                var reason = status.Status switch
                {
                    403 => "主机未开启文件传输（clipboard_sync）",
                    404 => "主机上该文件已过期",
                    410 => "主机上该文件已失效",
                    416 => "断点位置不合法",
                    _ => status.Error.Length > 0 ? status.Error : $"HTTP {status.Status}",
                };
                return new DownloadResult(false, savedFiles, savedBytes, $"{rel} 接收失败：{reason}");
            }

            if (File.Exists(dest))
            {
                TryDelete(dest);
            }
            File.Move(part, dest, overwrite: true);

            savedFiles++;
            savedBytes += new FileInfo(dest).Length;
        }

        var summary = savedFiles == 1
            ? $"已接收 {offer.Label}（{FormatSize(savedBytes)}）"
            : $"已接收 {savedFiles} 个文件（{FormatSize(savedBytes)}）";

        return new DownloadResult(true, savedFiles, savedBytes, summary);
    }

    /// <summary>
    /// 取 offer 里第 <paramref name="offerIndex"/> 个文件的字节到临时文件，返回路径。
    /// 这是「粘贴时下载」的落点：资源管理器请求 CFSTR_FILECONTENTS 时才调用，
    /// 文件落盘位置由用户粘贴到哪决定，不预先写进「下载」。
    /// </summary>
    public static string MaterializeFile(
        FileTransferOffer offer,
        int offerIndex,
        string host,
        int httpsPort)
    {
        if (offerIndex < 0 || offerIndex >= offer.Files.Count)
        {
            return string.Empty;
        }

        var entry = offer.Files[offerIndex];
        var rel = SafeRelativePath(entry.Path);
        if (rel.Length == 0)
        {
            return string.Empty;
        }

        var cert = CredStore.CrtPath;
        var key = CredStore.KeyPath;
        if (!File.Exists(cert) || !File.Exists(key))
        {
            return string.Empty;
        }

        var cacheDir = Path.Combine(Path.GetTempPath(), "MoonlightFileTransfer", offer.Id);
        Directory.CreateDirectory(cacheDir);

        var name = Path.GetFileName(rel.Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = offerIndex.ToString();
        }

        var dest = Path.Combine(cacheDir, $"{offerIndex}-{name}");

        // 已经取过且大小对上就直接复用（同一个文件可能被粘贴多次）
        if (File.Exists(dest) && (entry.Size <= 0 || new FileInfo(dest).Length == entry.Size))
        {
            return dest;
        }

        if (File.Exists(dest))
        {
            TryDelete(dest);
        }

        var route = $"/api/v1/file-transfer/{offer.Id}/{offerIndex}";
        var status = NativeTls.DownloadToFile(host, httpsPort, route, cert, key, 0, dest, out var error);
        if (status != 200 && status != 206)
        {
            TryDelete(dest);
            return string.Empty;
        }

        return dest;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes + " B";
        }

        double v = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        var i = -1;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }

        return v.ToString(v >= 100 ? "F0" : "F1") + " " + units[i];
    }

    /// <summary>把协议里的相对路径转成安全的本地相对路径（挡掉绝对路径、<c>..</c>、盘符）。</summary>
    private static string SafeRelativePath(string raw)
    {
        var parts = new List<string>();
        foreach (var seg in raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "." || seg == "..")
            {
                continue;
            }

            var clean = SanitizeSegment(seg, 120);
            if (clean.Length > 0)
            {
                parts.Add(clean);
            }
        }

        return string.Join("/", parts);
    }

    private static string SanitizeSegment(string value, int maxLength)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (Array.IndexOf(invalid, ch) >= 0 || ch == ':')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var text = sb.ToString().Trim().TrimEnd('.');
        if (text.Length > maxLength)
        {
            text = text[..maxLength];
        }

        return text;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
