using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Storage;

namespace MoonlightWinUI;

/// <summary>
/// 客户端 → 主机的文件传输：
///   1. 本地复制文件（剪贴板里有 StorageItems）时，把文件列表作为剪贴板帧 kind=4 发到主机
///      （foundation-panel 的 <c>file_transfer/inbound.rs::parse_offer</c> 会校验 id/路径/大小）
///   2. 主机粘贴时通过剪贴板帧 kind=5 下发 <c>{"ticket","id","index","offset","length"}</c>，
///      我们按 offset 读本地文件、<c>POST /api/v1/file-transfer/chunk/&lt;ticket&gt;</c> 回去
/// 协议参考：foundation-sunshine src/file_transfer/file_transfer_pull.h
/// </summary>
internal static class HostFileOffer
{
    private const int MaxEntries = 10000;
    private const int MaxPathUnits = 259;
    private const int MaxDepth = 32;
    /// <summary>发送前的大小上限（字节），由调用方按设置传入；&lt;= 0 表示不限制。</summary>
    public static long MaxTotalBytes = 1024L * 1024 * 1024;

    private sealed class Published
    {
        public string Id = string.Empty;
        public List<(string RelPath, string FullPath)> Files = new();
        public long TotalSize;
        public DateTime CreatedUtc = DateTime.UtcNow;
    }

    private static readonly List<Published> PublishedOffers = new();

    public static Action<string>? Logger;

    /// <summary>把本地剪贴板里的文件列表发给主机。返回 false 表示没发（空列表/校验失败/发送失败）。</summary>
    public static async Task<bool> PublishAsync(IReadOnlyList<IStorageItem> items)
    {
        if (items.Count == 0)
        {
            return false;
        }

        // 剪贴板里的 StorageItem 可能是快捷方式/虚拟项（.Name 会给出奇怪的相对路径），
        // 所以统一以 item.Path 为准，用 System.IO 判断文件/目录。
        var roots = new List<string>();
        foreach (var item in items)
        {
            var path = item.Path;
            if (string.IsNullOrWhiteSpace(path))
            {
                Logger?.Invoke($"file offer：跳过没有本地路径的项（{item.Name}）");
                continue;
            }

            roots.Add(path);
        }

        if (roots.Count == 0)
        {
            return false;
        }

        List<(string Rel, long Size, long Mtime, bool Dir)> entries;
        List<(string RelPath, string FullPath)> map;
        long total;

        try
        {
            (entries, map, total) = await Task.Run(() => Collect(roots)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"file offer：收集文件失败 {ex.Message}");
            return false;
        }

        if (map.Count == 0)
        {
            Logger?.Invoke("file offer：没有可发送的文件");
            return false;
        }

        if (MaxTotalBytes > 0 && total > MaxTotalBytes)
        {
            Logger?.Invoke($"file offer：总量 {total} 字节超过上限 {MaxTotalBytes}，不发送");
            return false;
        }

        var id = NewId();
        var json = BuildJson(id, entries);
        if (json.Length == 0)
        {
            return false;
        }

        if (json.Length > 60000)
        {
            Logger?.Invoke($"file offer：JSON 太大（{json.Length} 字节，{map.Count} 个文件），不发送");
            return false;
        }

        var rc = VideoSurface.SendClipboardFileOffer(json);
        Logger?.Invoke($"file offer → host id={id[..8]}… files={map.Count} bytes={total} json={json.Length} rc={rc}");
        if (rc != 0)
        {
            return false;
        }

        PublishedOffers.Add(new Published { Id = id, Files = map, TotalSize = total });
        while (PublishedOffers.Count > 4)
        {
            PublishedOffers.RemoveAt(0);
        }

        return true;
    }

    /// <summary>处理主机的分块请求（kind 5）。成功返回 true。</summary>
    public static bool HandleChunkRequest(string json, string host, int httpsPort)
    {
        string ticket;
        string id;
        int index;
        long offset;
        long length;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            ticket = root.TryGetProperty("ticket", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            id = root.TryGetProperty("id", out var i) ? i.GetString() ?? string.Empty : string.Empty;
            index = root.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var ixv) ? ixv : -1;
            offset = root.TryGetProperty("offset", out var o) && o.TryGetInt64(out var ov) ? ov : -1;
            length = root.TryGetProperty("length", out var l) && l.TryGetInt64(out var lv) ? lv : -1;
        }
        catch (JsonException ex)
        {
            Logger?.Invoke($"chunk 请求 JSON 解析失败：{ex.Message}");
            return false;
        }

        if (ticket.Length == 0 || id.Length == 0 || index < 0 || offset < 0 || length <= 0)
        {
            Logger?.Invoke($"chunk 请求参数非法 ticket={ticket} id={id} index={index} offset={offset} length={length}");
            return false;
        }

        Published? offer = null;
        foreach (var p in PublishedOffers)
        {
            if (string.Equals(p.Id, id, StringComparison.Ordinal) && index < p.Files.Count)
            {
                offer = p;
                break;
            }
        }

        if (offer is null)
        {
            Logger?.Invoke($"chunk 请求找不到本地文件 id={id[..Math.Min(8, id.Length)]}… index={index}");
            NativeTls.TryPostChunk(host, httpsPort, ticket, Array.Empty<byte>(), "gone", out _);
            return false;
        }

        var fullPath = offer.Files[index].FullPath;
        byte[] body;

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (offset > stream.Length)
            {
                Logger?.Invoke($"chunk 请求 offset 越界 file={fullPath} offset={offset} size={stream.Length}");
                NativeTls.TryPostChunk(host, httpsPort, ticket, Array.Empty<byte>(), "changed", out _);
                return false;
            }

            var want = (int)Math.Min(length, stream.Length - offset);
            body = new byte[want];
            stream.Position = offset;
            var read = 0;
            while (read < want)
            {
                var n = stream.Read(body, read, want - read);
                if (n <= 0)
                {
                    break;
                }

                read += n;
            }

            if (read != want)
            {
                body = body[..read];
            }
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"chunk 请求读文件失败 file={fullPath}：{ex.Message}");
            NativeTls.TryPostChunk(host, httpsPort, ticket, Array.Empty<byte>(), "unreadable", out _);
            return false;
        }

        var ok = NativeTls.TryPostChunk(host, httpsPort, ticket, body, null, out var error);
        Logger?.Invoke($"chunk → host ticket={ticket[..Math.Min(8, ticket.Length)]}… index={index} " +
                       $"offset={offset} bytes={body.Length} ok={ok}" +
                       (error.Length > 0 ? $" err={error}" : string.Empty));
        return ok;
    }

    // ---------------- 本地文件枚举 ----------------

    private static (List<(string Rel, long Size, long Mtime, bool Dir)> Entries,
                    List<(string RelPath, string FullPath)> Map,
                    long Total) Collect(IReadOnlyList<string> roots)
    {
        var entries = new List<(string, long, long, bool)>();
        var map = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        foreach (var root in roots)
        {
            var name = LeafName(root);
            if (name.Length == 0)
            {
                continue;
            }

            if (Directory.Exists(root))
            {
                WalkDir(root, name, 0, entries, map, seen, ref total);
            }
            else if (File.Exists(root))
            {
                AddFile(root, name, entries, map, seen, ref total);
            }
            else
            {
                Logger?.Invoke($"file offer：跳过不存在的路径 {root}");
            }
        }

        return (entries, map, total);
    }

    private static void WalkDir(
        string dir,
        string rel,
        int depth,
        List<(string Rel, long Size, long Mtime, bool Dir)> entries,
        List<(string RelPath, string FullPath)> map,
        HashSet<string> seen,
        ref long total)
    {
        if (depth > MaxDepth || entries.Count >= MaxEntries)
        {
            return;
        }

        if (!seen.Add(rel) || !IsValidRelative(rel))
        {
            Logger?.Invoke($"file offer：跳过非法/重复目录 {rel}");
            return;
        }

        long mtime;
        try
        {
            mtime = ToUnixSeconds(new DirectoryInfo(dir).LastWriteTimeUtc);
        }
        catch
        {
            mtime = 0;
        }

        // 目录条目必须在子项之前（主机校验 folder listed first）
        entries.Add((rel, 0, mtime, true));

        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(dir);
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"file offer：读取目录失败 {rel}：{ex.Message}");
            return;
        }

        foreach (var child in children)
        {
            if (entries.Count >= MaxEntries)
            {
                return;
            }

            var name = LeafName(child);
            if (name.Length == 0)
            {
                continue;
            }

            var childRel = rel + "/" + name;
            try
            {
                var info = new FileInfo(child);
                if (info.Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint))
                {
                    // 不跟随符号链接/联接点，避免环
                    continue;
                }

                if (Directory.Exists(child))
                {
                    WalkDir(child, childRel, depth + 1, entries, map, seen, ref total);
                }
                else
                {
                    AddFile(child, childRel, entries, map, seen, ref total);
                }
            }
            catch (Exception ex)
            {
                Logger?.Invoke($"file offer：跳过 {name}（{ex.Message}）");
            }
        }
    }

    private static void AddFile(
        string fullPath,
        string rel,
        List<(string Rel, long Size, long Mtime, bool Dir)> entries,
        List<(string RelPath, string FullPath)> map,
        HashSet<string> seen,
        ref long total)
    {
        if (!seen.Add(rel) || !IsValidRelative(rel))
        {
            Logger?.Invoke($"file offer：跳过非法/重复文件 {rel}");
            return;
        }

        long size = 0;
        long mtime = 0;
        try
        {
            var info = new FileInfo(fullPath);
            size = info.Length;
            mtime = ToUnixSeconds(info.LastWriteTimeUtc);
        }
        catch
        {
        }

        total += size;
        entries.Add((rel, size, mtime, false));
        map.Add((rel, fullPath));
    }

    /// <summary>取路径最后一段（兼容末尾带分隔符的目录路径）。</summary>
    private static string LeafName(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var idx = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
    }

    private static string BuildJson(string id, List<(string Rel, long Size, long Mtime, bool Dir)> entries)
    {
        try
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id", id);
                writer.WriteString("type", "clipboard");
                writer.WriteStartArray("files");
                foreach (var e in entries)
                {
                    writer.WriteStartObject();
                    writer.WriteString("path", e.Rel);
                    writer.WriteNumber("size", e.Size);
                    if (e.Dir)
                    {
                        writer.WriteBoolean("dir", true);
                    }

                    writer.WriteNumber("mtime", e.Mtime);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"file offer：JSON 构造失败 {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary>单段都合法 + 总长度不超限（对齐 foundation-panel 的 valid_component/MAX_PATH_UNITS）。</summary>
    private static bool IsValidRelative(string rel)
    {
        if (string.IsNullOrEmpty(rel))
        {
            return false;
        }

        if (rel.Replace('/', '\\').Length > MaxPathUnits)
        {
            return false;
        }

        foreach (var seg in rel.Split('/'))
        {
            if (seg.Length == 0 || seg == "." || seg == "..")
            {
                return false;
            }

            if (seg.IndexOfAny(new[] { '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
            {
                return false;
            }

            if (seg.EndsWith(' ') || seg.EndsWith('.'))
            {
                return false;
            }

            var stem = seg;
            var dot = stem.IndexOf('.');
            if (dot >= 0)
            {
                stem = stem[..dot];
            }

            if (IsReserved(stem))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReserved(string stem)
    {
        var upper = stem.Trim().ToUpperInvariant();
        if (upper is "CON" or "PRN" or "AUX" or "NUL")
        {
            return true;
        }

        return upper.Length == 4 &&
               (upper.StartsWith("COM") || upper.StartsWith("LPT")) &&
               char.IsDigit(upper[3]);
    }

    private static long ToUnixSeconds(DateTime value)
    {
        try
        {
            return new DateTimeOffset(value).ToUnixTimeSeconds();
        }
        catch
        {
            return 0;
        }
    }

    private static string NewId()
    {
        var bytes = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
