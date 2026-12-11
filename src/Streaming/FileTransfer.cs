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
                        Path = rel.Replace('\\', '/').Trim('/'),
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
