using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;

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
    private const int MaxJsonChars = 60000;
    private const int MaxPublishedOffers = 4;
    // 常规分块请求为 1 MiB；异常的超大请求最多只分配这么多，避免按请求长度直接分配。
    private const int MaxChunkBytes = 4 * 1024 * 1024;

    internal enum PublishStatus
    {
        Success,
        Empty,
        Unavailable,
        Duplicate,
        TooLarge,
        ManifestTooLarge,
        SendFailed,
    }

    /// <summary>发布结果；FileCount 仅在 Success 时表示实际发送的清单文件数。</summary>
    internal readonly record struct PublishResult(PublishStatus Status, int FileCount = 0);

    private sealed class PublishedFile
    {
        public string RelPath = string.Empty;
        public string FullPath = string.Empty;
        public long Size;
        public long LastWriteTimeUtcTicks;
    }

    private sealed class Published
    {
        public string Id = string.Empty;
        public List<PublishedFile> Files = new();
        public long TotalSize;
    }

    private sealed class CollectResult
    {
        public List<(string Rel, long Size, long Mtime, bool Dir)> Entries = new();
        public List<PublishedFile> Files = new();
        public long Total;
    }

    private sealed class CollectException : Exception
    {
        public PublishStatus Status { get; }

        public CollectException(PublishStatus status, string message) : base(message)
        {
            Status = status;
        }
    }

    private static readonly object PublishedLock = new();
    private static readonly List<Published> PublishedOffers = new();
    private static int _publishGeneration;

    public static Action<string>? Logger;

    /// <summary>
    /// 把本地剪贴板里的文件列表发给主机。列表项不完整、重名、超限或发送失败时整批拒绝，
    /// 不会只发送其中一部分。取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<PublishResult> PublishAsync(
        IReadOnlyList<IStorageItem> items, long maxTotalBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (items is null || items.Count == 0)
        {
            return new PublishResult(PublishStatus.Empty);
        }

        // 剪贴板里的 StorageItem 可能是快捷方式/虚拟项（.Name 会给出奇怪的相对路径），
        // 所以统一以 item.Path 为准，用 System.IO 判断文件/目录。
        var roots = new List<string>(items.Count);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? path;
            try
            {
                path = item?.Path;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger?.Invoke("file offer：无法读取剪贴板项路径，不发送");
                return new PublishResult(PublishStatus.Unavailable);
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                Logger?.Invoke("file offer：存在没有本地路径的项，不发送");
                return new PublishResult(PublishStatus.Unavailable);
            }

            roots.Add(path);
        }

        int startGeneration;
        lock (PublishedLock)
        {
            startGeneration = _publishGeneration;
        }

        CollectResult collected;
        try
        {
            collected = await Task.Run(() => Collect(roots, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CollectException ex)
        {
            Logger?.Invoke($"file offer：{ex.Message}，不发送");
            return new PublishResult(ex.Status);
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"file offer：收集文件失败（{ex.GetType().Name}），不发送");
            return new PublishResult(PublishStatus.Unavailable);
        }

        if (collected.Files.Count == 0)
        {
            Logger?.Invoke("file offer：没有可发送的文件");
            return new PublishResult(PublishStatus.Empty);
        }

        if (maxTotalBytes > 0 && collected.Total > maxTotalBytes)
        {
            Logger?.Invoke($"file offer：总量 {collected.Total} 字节超过上限 {maxTotalBytes}，不发送");
            return new PublishResult(PublishStatus.TooLarge);
        }

        var id = NewId();
        var json = BuildJson(id, collected.Entries);
        if (json.Length == 0)
        {
            Logger?.Invoke("file offer：JSON 构造失败，不发送");
            return new PublishResult(PublishStatus.Unavailable);
        }

        if (json.Length > MaxJsonChars)
        {
            Logger?.Invoke($"file offer：JSON 太大（{json.Length} 字节，{collected.Files.Count} 个文件），不发送");
            return new PublishResult(PublishStatus.ManifestTooLarge);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 先登记再发送：主机可能在 SendClipboardFileOffer 返回前就立刻来取分块。
        // 失败时撤销；ClearPublishedOffers 会清空并推进 generation，避免关闭后重新登记。
        var published = new Published { Id = id, Files = collected.Files, TotalSize = collected.Total };
        lock (PublishedLock)
        {
            if (_publishGeneration != startGeneration)
            {
                Logger?.Invoke("file offer：发布已取消，不发送");
                return new PublishResult(PublishStatus.SendFailed);
            }

            // 先只登记，不淘汰旧项：发送失败时旧发布仍可继续被主机拉取。
            PublishedOffers.Add(published);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            RemovePublished(id);
            throw;
        }

        int rc;
        try
        {
            rc = VideoSurface.SendClipboardFileOffer(json);
        }
        catch (Exception ex)
        {
            RemovePublished(id);
            Logger?.Invoke($"file offer → host 发送异常 {ex.GetType().Name} files={collected.Files.Count} bytes={collected.Total}");
            return new PublishResult(PublishStatus.SendFailed);
        }

        if (rc != 0)
        {
            RemovePublished(id);
            Logger?.Invoke($"file offer → host id_len={id.Length} files={collected.Files.Count} bytes={collected.Total} json={json.Length} rc={rc}");
            return new PublishResult(PublishStatus.SendFailed);
        }

        lock (PublishedLock)
        {
            while (PublishedOffers.Count > MaxPublishedOffers)
            {
                PublishedOffers.RemoveAt(0);
            }
        }

        Logger?.Invoke($"file offer → host id_len={id.Length} files={collected.Files.Count} bytes={collected.Total} json={json.Length} rc={rc}");
        return new PublishResult(PublishStatus.Success, collected.Files.Count);
    }

    /// <summary>窗口关闭时清空已发布列表，之后到达的分块请求按 gone 处理。</summary>
    public static void ClearPublishedOffers()
    {
        lock (PublishedLock)
        {
            PublishedOffers.Clear();
            _publishGeneration++;
        }
    }

    private static void RemovePublished(string id)
    {
        lock (PublishedLock)
        {
            for (var i = PublishedOffers.Count - 1; i >= 0; i--)
            {
                if (string.Equals(PublishedOffers[i].Id, id, StringComparison.Ordinal))
                {
                    PublishedOffers.RemoveAt(i);
                }
            }
        }
    }

    private static void PostChunkError(string host, int httpsPort, string ticket, string errorWord)
    {
        NativeTls.TryPostChunk(host, httpsPort, ticket, Array.Empty<byte>(), errorWord, out _);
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
            if (root.ValueKind != JsonValueKind.Object)
            {
                Logger?.Invoke("chunk 请求参数非法：不是对象");
                return false;
            }

            ticket = ReadString(root, "ticket");
            id = ReadString(root, "id");
            index = root.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number && ix.TryGetInt32(out var ixv) ? ixv : -1;
            offset = root.TryGetProperty("offset", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out var ov) ? ov : -1;
            length = root.TryGetProperty("length", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt64(out var lv) ? lv : -1;
        }
        catch (JsonException ex)
        {
            Logger?.Invoke($"chunk 请求 JSON 解析失败（{ex.GetType().Name} line={ex.LineNumber} pos={ex.BytePositionInLine}）");
            return false;
        }

        if (ticket.Length == 0 || id.Length == 0 || index < 0 || offset < 0 || length <= 0)
        {
            Logger?.Invoke($"chunk 请求参数非法 id_len={id.Length} index={index} offset={offset} length={length}");
            return false;
        }

        PublishedFile? file = null;
        lock (PublishedLock)
        {
            foreach (var p in PublishedOffers)
            {
                if (string.Equals(p.Id, id, StringComparison.Ordinal))
                {
                    if (index < p.Files.Count)
                    {
                        file = p.Files[index];
                    }

                    break;
                }
            }
        }

        if (file is null)
        {
            Logger?.Invoke($"chunk 请求找不到本地文件 id_len={id.Length} index={index}");
            PostChunkError(host, httpsPort, ticket, "gone");
            return false;
        }

        var fullPath = file.FullPath;
        byte[] body;

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.LastWriteTimeUtcTicks)
            {
                Logger?.Invoke($"chunk 请求源文件已变更 id_len={id.Length} index={index} offset={offset}");
                PostChunkError(host, httpsPort, ticket, "changed");
                return false;
            }

            using var stream = OpenReadShared(fullPath);
            if (stream.Length != file.Size || !StillMatches(file))
            {
                Logger?.Invoke($"chunk 请求源文件已变更 id_len={id.Length} index={index} offset={offset}");
                PostChunkError(host, httpsPort, ticket, "changed");
                return false;
            }

            if (offset > stream.Length)
            {
                Logger?.Invoke($"chunk 请求 offset 越界 id_len={id.Length} index={index} offset={offset} size={stream.Length}");
                PostChunkError(host, httpsPort, ticket, "changed");
                return false;
            }

            long requested = Math.Min(length, MaxChunkBytes);
            if (length > MaxChunkBytes)
            {
                Logger?.Invoke($"chunk 请求长度超限，按上限 {MaxChunkBytes} 字节处理 index={index}");
            }

            var want = (int)Math.Min(requested, stream.Length - offset);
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
                Logger?.Invoke($"chunk 请求源文件读取不足 id_len={id.Length} index={index} offset={offset} want={want} read={read}");
                PostChunkError(host, httpsPort, ticket, "changed");
                return false;
            }

            if (stream.Length != file.Size || !StillMatches(file))
            {
                Logger?.Invoke($"chunk 请求源文件已变更 id_len={id.Length} index={index} offset={offset}");
                PostChunkError(host, httpsPort, ticket, "changed");
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Logger?.Invoke($"chunk 请求源文件已变更 id_len={id.Length} index={index} offset={offset}");
            PostChunkError(host, httpsPort, ticket, "changed");
            return false;
        }
        catch (Exception ex)
        {
            Logger?.Invoke($"chunk 请求读文件失败 id_len={id.Length} index={index}（{ex.GetType().Name}）");
            PostChunkError(host, httpsPort, ticket, "unreadable");
            return false;
        }

        var ok = NativeTls.TryPostChunk(host, httpsPort, ticket, body, null, out var error);
        Logger?.Invoke($"chunk → host index={index} offset={offset} bytes={body.Length} ok={ok}" +
                       (error.Length > 0 ? $" err_len={error.Length}" : string.Empty));
        return ok;
    }

    private static string ReadString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool StillMatches(PublishedFile file)
    {
        var info = new FileInfo(file.FullPath);
        return info.Exists && info.Length == file.Size && info.LastWriteTimeUtc.Ticks == file.LastWriteTimeUtcTicks;
    }

    private static FileStream OpenReadShared(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    // ---------------- 本地文件枚举 ----------------

    private static CollectResult Collect(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        var result = new CollectResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = LeafName(root);
            if (name.Length == 0 || !IsValidRelative(name))
            {
                throw new CollectException(PublishStatus.Unavailable, "存在无法表示的剪贴板项路径");
            }

            FileAttributes rootAttributes;
            try
            {
                rootAttributes = File.GetAttributes(root);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new CollectException(PublishStatus.Unavailable, $"剪贴板项已不存在或无法访问（{ex.GetType().Name}）");
            }

            if (rootAttributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new CollectException(PublishStatus.Unavailable, "包含不支持的重解析点");
            }

            if (rootAttributes.HasFlag(FileAttributes.Directory))
            {
                WalkDir(root, name, 0, result, seen, cancellationToken);
            }
            else
            {
                AddFile(root, name, result, seen, cancellationToken);
            }
        }

        return result;
    }

    private static void WalkDir(
        string dir,
        string rel,
        int depth,
        CollectResult result,
        HashSet<string> seen,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaxDepth)
        {
            throw new CollectException(PublishStatus.Unavailable, "目录层级过深");
        }

        if (!IsValidRelative(rel))
        {
            throw new CollectException(PublishStatus.Unavailable, "存在无法表示的相对路径");
        }

        long mtime;
        try
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new CollectException(PublishStatus.Unavailable, "包含不支持的重解析点");
            }

            mtime = ToUnixSeconds(info.LastWriteTimeUtc);
        }
        catch (CollectException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CollectException(PublishStatus.Unavailable, $"读取目录信息失败（{ex.GetType().Name}）");
        }

        if (!seen.Add(rel))
        {
            throw new CollectException(PublishStatus.Duplicate, "存在同名或重复项，请改名或分开后重试");
        }

        if (result.Entries.Count >= MaxEntries)
        {
            throw new CollectException(PublishStatus.ManifestTooLarge, "清单条目过多");
        }

        // 目录条目必须在子项之前（主机校验 folder listed first）
        result.Entries.Add((rel, 0, mtime, true));

        string[] children;
        try
        {
            children = Directory.GetFileSystemEntries(dir);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CollectException(PublishStatus.Unavailable, $"读取目录失败（{ex.GetType().Name}）");
        }

        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = LeafName(child);
            if (name.Length == 0)
            {
                throw new CollectException(PublishStatus.Unavailable, "存在无法表示的子项路径");
            }

            var childRel = rel + "/" + name;
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(child);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new CollectException(PublishStatus.Unavailable, $"读取子项信息失败（{ex.GetType().Name}）");
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // 不跟随符号链接/联接点；但也不能默默跳过而造成部分清单。
                throw new CollectException(PublishStatus.Unavailable, "包含不支持的重解析点");
            }

            if (attributes.HasFlag(FileAttributes.Directory))
            {
                WalkDir(child, childRel, depth + 1, result, seen, cancellationToken);
            }
            else
            {
                AddFile(child, childRel, result, seen, cancellationToken);
            }
        }
    }

    private static void AddFile(
        string fullPath,
        string rel,
        CollectResult result,
        HashSet<string> seen,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidRelative(rel))
        {
            throw new CollectException(PublishStatus.Unavailable, "存在无法表示的相对路径");
        }

        if (!seen.Add(rel))
        {
            throw new CollectException(PublishStatus.Duplicate, "存在同名或重复项，请改名或分开后重试");
        }

        long size;
        long mtime;
        long lastWriteUtcTicks;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                throw new CollectException(PublishStatus.Unavailable, "文件已不存在或无法访问");
            }

            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new CollectException(PublishStatus.Unavailable, "包含不支持的重解析点");
            }

            size = info.Length;
            var lastWriteUtc = info.LastWriteTimeUtc;
            mtime = ToUnixSeconds(lastWriteUtc);
            lastWriteUtcTicks = lastWriteUtc.Ticks;
        }
        catch (CollectException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CollectException(PublishStatus.Unavailable, $"读取文件信息失败（{ex.GetType().Name}）");
        }

        // 元数据可读不代表内容可读：只打开只读句柄探测，不读取内容；不可访问或独占锁时整批拒绝。
        try
        {
            using (OpenReadShared(fullPath))
            {
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CollectException(PublishStatus.Unavailable, $"文件无法以只读方式打开（{ex.GetType().Name}）");
        }

        if (result.Entries.Count >= MaxEntries)
        {
            throw new CollectException(PublishStatus.ManifestTooLarge, "清单条目过多");
        }

        if (size > long.MaxValue - result.Total)
        {
            throw new CollectException(PublishStatus.TooLarge, "文件总量过大");
        }

        result.Total += size;
        result.Entries.Add((rel, size, mtime, false));
        result.Files.Add(new PublishedFile
        {
            RelPath = rel,
            FullPath = fullPath,
            Size = size,
            LastWriteTimeUtcTicks = lastWriteUtcTicks,
        });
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
        catch (Exception)
        {
            Logger?.Invoke("file offer：JSON 构造失败");
            return string.Empty;
        }
    }

    /// <summary>单段都合法 + 总长度不超限（对齐 foundation-panel 的 valid_component/MAX_PATH_UNITS）。</summary>
    internal static bool IsValidRelative(string rel)
    {
        if (string.IsNullOrEmpty(rel))
        {
            return false;
        }

        rel = rel.Replace('\\', '/');
        foreach (var ch in rel)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        if (rel.Length > MaxPathUnits)
        {
            return false;
        }

        foreach (var seg in rel.Split('/'))
        {
            if (seg.Length == 0 || seg == "." || seg == "..")
            {
                return false;
            }

            if (seg.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0)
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
