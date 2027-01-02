using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MoonlightWinUI;

/// <summary>
/// 主机通过剪贴板帧（kind=4）推来的文件 offer。
/// 协议见 foundation-sunshine <c>src/file_transfer/file_transfer.h</c>：
/// <code>
/// {"version":2,"id":"&lt;64 hex&gt;","type":"file"|"files","source":"clipboard"|"send",
///  "total_size":N,"expires_in":3600,
///  "files":[{"path":"rel/path","size":N,"dir":false,"mtime":0}, ...]}
/// </code>
/// 文件内容不预先下载：粘贴时由 <see cref="HostDownloadStream"/> 按需从主机拉取。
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

/// <summary>offer 解析与格式化（下载/落盘逻辑在 StreamWindow + HostDownloadStream 里）。</summary>
internal static class FileTransfer
{
    public static Action<string>? Logger;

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

            if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
            {
                error = "offer id 非法";
                return false;
            }

            var id = idEl.GetString() ?? string.Empty;
            if (id.Length != 64 || !id.All(Uri.IsHexDigit))
            {
                error = "offer id 非法";
                return false;
            }

            if (!TryReadOptionalString(root, "type", out var type))
            {
                error = "offer type 类型非法";
                return false;
            }

            if (!TryReadOptionalString(root, "source", out var source))
            {
                error = "offer source 类型非法";
                return false;
            }

            var entries = new List<FileTransferOffer.Entry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directoryPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long filesTotal = 0;

            if (root.TryGetProperty("files", out var filesEl))
            {
                if (filesEl.ValueKind != JsonValueKind.Array)
                {
                    error = "offer files 类型非法";
                    return false;
                }

                foreach (var item in filesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("path", out var p) || p.ValueKind != JsonValueKind.String)
                    {
                        error = "offer 条目路径非法";
                        return false;
                    }

                    var rel = NormalizeRelative(p.GetString() ?? string.Empty);
                    if (rel.Length == 0 || !HostFileOffer.IsValidRelative(rel))
                    {
                        error = "offer 条目路径非法";
                        return false;
                    }

                    if (!seen.Add(rel))
                    {
                        error = "offer 条目路径重复";
                        return false;
                    }

                    bool dir;
                    if (item.TryGetProperty("dir", out var dirEl))
                    {
                        if (dirEl.ValueKind == JsonValueKind.True)
                        {
                            dir = true;
                        }
                        else if (dirEl.ValueKind == JsonValueKind.False)
                        {
                            dir = false;
                        }
                        else
                        {
                            error = "offer 条目 dir 类型非法";
                            return false;
                        }
                    }
                    else
                    {
                        dir = false;
                    }

                    long size;
                    if (dir)
                    {
                        // 目录允许省略 size 或显式 0；若给出其他数值仍作非负整数校验，但不计入总量。
                        if (!TryReadOptionalSize(item, "size", out size))
                        {
                            error = "offer 条目大小非法";
                            return false;
                        }
                    }
                    else if (!item.TryGetProperty("size", out _) || !TryReadOptionalSize(item, "size", out size))
                    {
                        // 普通文件缺 size 不能当作零字节文件。
                        error = "offer 条目缺少或非法 size";
                        return false;
                    }

                    // 文件不能同时作为任何其他条目的父目录；双向检查，不依赖条目顺序。
                    for (int slash = rel.IndexOf('/'); slash >= 0; slash = rel.IndexOf('/', slash + 1))
                    {
                        if (filePaths.Contains(rel[..slash]))
                        {
                            error = "offer 路径冲突：文件被用作父目录";
                            return false;
                        }
                    }

                    if (!dir && directoryPrefixes.Contains(rel))
                    {
                        error = "offer 路径冲突：文件被用作父目录";
                        return false;
                    }

                    if (!dir)
                    {
                        if (size > long.MaxValue - filesTotal)
                        {
                            error = "offer 文件大小总和溢出";
                            return false;
                        }

                        filesTotal += size;
                    }

                    for (int slash = rel.IndexOf('/'); slash >= 0; slash = rel.IndexOf('/', slash + 1))
                    {
                        directoryPrefixes.Add(rel[..slash]);
                    }

                    if (!dir)
                    {
                        filePaths.Add(rel);
                    }

                    entries.Add(new FileTransferOffer.Entry { Path = rel, Size = size, Dir = dir });
                }

                if (entries.Count == 0)
                {
                    error = "offer 里没有文件";
                    return false;
                }
            }
            else
            {
                // 旧版单文件 offer：只有 name/size/download_url，没有 files 数组。
                if (!root.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                {
                    error = "offer 里没有文件";
                    return false;
                }

                var rel = NormalizeRelative(nameEl.GetString() ?? string.Empty);
                if (rel.Length == 0 || !HostFileOffer.IsValidRelative(rel))
                {
                    error = "offer 条目路径非法";
                    return false;
                }

                if (!root.TryGetProperty("size", out _) || !TryReadOptionalSize(root, "size", out var size))
                {
                    error = "offer 条目缺少或非法 size";
                    return false;
                }

                entries.Add(new FileTransferOffer.Entry { Path = rel, Size = size, Dir = false });
                filesTotal = size;
            }

            if (!TryReadOptionalSize(root, "total_size", out var declaredTotal))
            {
                error = "offer total_size 非法";
                return false;
            }

            if (declaredTotal > 0 && declaredTotal != filesTotal)
            {
                error = "offer total_size 与文件大小总和不一致";
                return false;
            }

            offer = new FileTransferOffer
            {
                Id = id,
                Type = type,
                Source = source,
                TotalSize = declaredTotal > 0 ? declaredTotal : filesTotal,
                Files = entries,
            };
            return true;
        }
        catch (JsonException ex)
        {
            error = "offer JSON 解析失败";
            Logger?.Invoke($"offer JSON 解析失败（{ex.GetType().Name} line={ex.LineNumber} pos={ex.BytePositionInLine}）");
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
        {
            error = "offer 解析失败";
            Logger?.Invoke($"offer 解析失败（{ex.GetType().Name}）");
            return false;
        }
    }

    // 仅移除尾部斜杠；前导 / 或 \\（含 UNC）保留，交由 IsValidRelative 拒绝。
    private static string NormalizeRelative(string path) => path.Replace('\\', '/').TrimEnd('/');

    private static bool TryReadOptionalString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var el))
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = el.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryReadOptionalSize(JsonElement root, string name, out long value)
    {
        value = 0;
        if (!root.TryGetProperty(name, out var el))
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt64(out value) || value < 0)
        {
            return false;
        }

        return true;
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
}
