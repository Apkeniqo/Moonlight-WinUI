using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MoonlightWinUI;

/// <summary>一台已配对的电脑。</summary>
public sealed class HostEntry
{
    /// <summary>连接用的地址（主机名或 IP），发请求都用它。</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>显示名（一般是主机自己报的 hostname），空就用地址。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Sunshine 的 HTTP 端口（默认 47989；HTTPS 取 -5）。</summary>
    public int Port { get; set; } = 47989;

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Address : Name;

    /// <summary>网卡 MAC（唤醒用），从 /serverinfo 里拿，可能为空。</summary>
    public string Mac { get; set; } = string.Empty;

    /// <summary>
    /// 配对时拿到的服务器证书 SHA256（hex，小写）。
    /// 连接时用它校验对端证书：同一个域名/端口后面可能挂不同机器（FRP 端口映射），
    /// 不校验的话会连到没配对过的那台。空 = 老记录，首次连接时补记。
    /// </summary>
    public string ServerCertSha256 { get; set; } = string.Empty;

    /// <summary>
    /// 同一台电脑的其他可用地址（换了 IP / 又加了域名后，旧地址不丢）。
    /// <see cref="Address"/> 是首选；连接时按 Address → AltAddresses 顺序探测，谁可达用谁。
    /// </summary>
    public List<string> AltAddresses { get; set; } = new();

    /// <summary>主地址 + 备选地址（去重、去空，保持顺序）。</summary>
    [JsonIgnore]
    public IReadOnlyList<string> AllAddresses
    {
        get
        {
            var list = new List<string>();

            void Push(string? value)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return;
                }

                var trimmed = value.Trim();
                if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(trimmed);
                }
            }

            Push(Address);
            if (AltAddresses is not null)
            {
                foreach (var alt in AltAddresses)
                {
                    Push(alt);
                }
            }

            return list;
        }
    }

    [JsonIgnore]
    public int HttpsPort => Math.Max(1, Port - 5);
}

/// <summary>
/// 电脑列表的持久化：exe 同目录的 hosts.json。
/// 配对成功后往里加一条，启动时读出来生成卡片 —— 不再写死。
/// </summary>
public static class HostStore
{
    /// <summary>
    /// 数据文件统一放在 %LOCALAPPDATA%\MoonlightForPC\（安装版目录在 Program Files，写不进去）。
    /// 首次运行会把 exe 同目录的旧文件迁移过来。
    /// </summary>
    internal static string ResolveDataPath(string fileName)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoonlightForPC");

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
            return Path.Combine(AppContext.BaseDirectory, fileName);
        }

        var target = Path.Combine(dir, fileName);

        try
        {
            if (!File.Exists(target))
            {
                var legacy = Path.Combine(AppContext.BaseDirectory, fileName);
                if (File.Exists(legacy))
                {
                    File.Copy(legacy, target);
                }
            }
        }
        catch
        {
        }

        return target;
    }

    public static string FilePath { get; } = ResolveDataPath("hosts.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>首次运行不再预置电脑，完全由用户配对/手动添加。</summary>
    private static List<HostEntry> Defaults() => new();

    public static List<HostEntry> Load()
    {
        try
        {
            // 读也要走候选链：主目录可能写不进（或历史上只写到了 TEMP / 程序目录）
            var existing = AppDataStore.FindExisting("hosts.json");
            if (existing is not null)
            {
                var list = JsonSerializer.Deserialize<List<HostEntry>>(File.ReadAllText(existing), JsonOptions);
                if (list is { Count: > 0 })
                {
                    var cleaned = list
                        .Where(h => !string.IsNullOrWhiteSpace(h.Address))
                        .Select(h =>
                        {
                            h.Address = h.Address.Trim();
                            h.Name = string.IsNullOrWhiteSpace(h.Name) ? h.Address : h.Name.Trim();
                            h.Port = h.Port is > 0 and <= 65535 ? h.Port : 47989;
                            h.AltAddresses ??= new List<string>();
                            h.AltAddresses = h.AltAddresses
                                .Where(a => !string.IsNullOrWhiteSpace(a))
                                .Select(a => a.Trim())
                                .Where(a => !string.Equals(a, h.Address, StringComparison.OrdinalIgnoreCase))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            // 历史上 Sunshine 在主机有虚拟/隧道网卡时会返回 00:00:00:00:00:00，
                            // 这种值存进来后会让「电脑详情」永远显示全 0、WOL 也发不出去
                            if (!HostApi.IsValidMac(h.Mac))
                            {
                                h.Mac = string.Empty;
                            }
                            return h;
                        })
                        // 按「地址 + 端口」去重：同一 IP 可能挂多台机器（FRP 端口映射），
                        // 只按地址去重会把它们压成一张卡片
                        .GroupBy(h => $"{h.Address}:{h.Port}", StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToList();

                    if (cleaned.Count > 0)
                    {
                        return cleaned;
                    }
                }
            }
        }
        catch
        {
            // 文件坏了就当没有，下面写一份新的
        }

        var defaults = Defaults();
        TrySave(defaults);
        return defaults;
    }

    public static void Save(IReadOnlyList<HostEntry> hosts) => TrySave(hosts);

    private static void TrySave(IReadOnlyList<HostEntry> hosts)
    {
        var json = JsonSerializer.Serialize(hosts, JsonOptions);
        if (!AppDataStore.TryWrite("hosts.json", json))
        {
            try
            {
                // 兜底不能写程序目录（安装版在 Program Files，普通权限写不进去）
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "MoonlightForPC-hoststore-error.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} 所有候选目录都写不进去（count={hosts.Count}）{Environment.NewLine}");
            }
            catch { }
        }
    }

    /// <summary>记录某台主机的服务器证书指纹（hex 小写）。地址可以是主地址，也可以是备选地址。</summary>
    public static void SetServerCertFingerprint(List<HostEntry> hosts, string address, int port, string fingerprint)
    {
        var entry = FindByAddress(hosts, address, port);
        if (entry is not null)
        {
            entry.ServerCertSha256 = fingerprint ?? string.Empty;
        }
    }

    /// <summary>
    /// 找包含该地址的条目：主地址或任一备选地址（换 IP 后旧地址/新地址都指向同一台电脑）。
    /// </summary>
    public static HostEntry? FindByAddress(IEnumerable<HostEntry> hosts, string address, int port)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var trimmed = address.Trim();
        return hosts.FirstOrDefault(h =>
            h.Port == port &&
            (string.Equals(h.Address, trimmed, StringComparison.OrdinalIgnoreCase) ||
             (h.AltAddresses is not null &&
              h.AltAddresses.Any(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase)))));
    }

    /// <summary>按 地址（主地址或别名）+ 端口 查已记录的证书指纹；没有则返回空串。</summary>
    public static string GetServerCertFingerprint(IEnumerable<HostEntry> hosts, string address, int port)
    {
        var overridden = GetPinOverride(address, port);
        if (overridden.Length > 0)
        {
            return overridden;
        }

        return FindByAddress(hosts, address, port)?.ServerCertSha256 ?? string.Empty;
    }

    // ---- 换 IP 用的临时指纹覆盖 ----
    // 同一台电脑换了 IP 后，新地址在 hosts.json 里没有指纹；而 NativeTls 是"未 pin 一律拒绝"，
    // 探配对状态会被直接挡掉 → 误判成没配对、要求重新配对。
    // 配对对话框在探测前会用 hostname 找到旧条目，把旧指纹临时挂在这里，
    // 让 NativeTls（读的是磁盘 hosts.json）也能校验通过。配对结束后清除。
    private static readonly Dictionary<string, string> PinOverrides = new(StringComparer.OrdinalIgnoreCase);

    private static string PinKey(string address, int port) => $"{address.Trim()}:{port}";

    public static void SetPinOverride(string address, int port, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(fingerprint))
        {
            return;
        }

        PinOverrides[PinKey(address, port)] = fingerprint.Trim();
    }

    public static void ClearPinOverride(string address, int port)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        PinOverrides.Remove(PinKey(address, port));
    }

    public static string GetPinOverride(string address, int port)
        => !string.IsNullOrWhiteSpace(address) && PinOverrides.TryGetValue(PinKey(address, port), out var fp)
            ? fp
            : string.Empty;

    /// <summary>加一台电脑（按地址去重）；返回 true 表示是新加的。</summary>
    public static bool AddOrUpdate(List<HostEntry> hosts, string address, string? name, int port = 47989)
    {
        address = address.Trim();
        if (address.Length == 0)
        {
            return false;
        }

        if (port is <= 0 or > 65535)
        {
            port = 47989;
        }

        var existing = hosts.FirstOrDefault(h =>
            string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase) && h.Port == port);

        // 这个地址可能已经是某台电脑的备选地址（之前就加过）：直接当同一台处理
        existing ??= FindByAddress(hosts, address, port);

        // 同一台电脑换了 IP / 又加了域名：hostname 相同且端口相同 → **保留原地址**，
        // 新地址追加到 AltAddresses（不替换；连接时任一地址可用都能连）。
        // 端口不同说明是另一台机器（同 IP 不同端口是 FRP 映射的常见形态），不能互相当成"换 IP"。
        if (existing is null && !string.IsNullOrWhiteSpace(name))
        {
            var trimmedName = name.Trim();
            existing = hosts.FirstOrDefault(h =>
                h.Port == port &&
                !string.IsNullOrWhiteSpace(h.Name) &&
                string.Equals(h.Name, trimmedName, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                AddAlternateAddress(existing, address);
                return false;
            }
        }

        if (existing is null)
        {
            hosts.Add(new HostEntry
            {
                Address = address,
                Name = string.IsNullOrWhiteSpace(name) ? address : name.Trim(),
                Port = port,
            });
            return true;
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            existing.Name = name.Trim();
        }

        existing.Port = port;
        return false;
    }

    /// <summary>把地址追加成备选地址（与主地址/已有别名去重）。</summary>
    private static void AddAlternateAddress(HostEntry host, string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        var trimmed = address.Trim();
        host.AltAddresses ??= new List<string>();

        if (string.Equals(host.Address, trimmed, StringComparison.OrdinalIgnoreCase) ||
            host.AltAddresses.Any(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        host.AltAddresses.Add(trimmed);
    }
}
