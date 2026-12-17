using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MoonlightWinUI;

/// <summary>主机上的一个应用（Sunshine 的 /applist 条目）。封面图异步补上。</summary>
public sealed class AppEntry : INotifyPropertyChanged
{
    private ImageSource? _boxArt;

    public AppEntry(int id, string title, bool hdr)
    {
        Id = id;
        Title = title;
        IsHdr = hdr;
    }

    public int Id { get; }

    public string Title { get; }

    public bool IsHdr { get; }

    private double _cardWidth = 170;
    private double _cardHeight = 240;

    /// <summary>卡片尺寸（随窗口大小变化，由主窗口算好写进来）。</summary>
    public double CardWidth
    {
        get => _cardWidth;
        set
        {
            if (Math.Abs(_cardWidth - value) < 0.5) { return; }
            _cardWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardWidth)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SlotWidth)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TitleMargin)));
        }
    }

    public double CardHeight
    {
        get => _cardHeight;
        set
        {
            if (Math.Abs(_cardHeight - value) < 0.5) { return; }
            _cardHeight = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardHeight)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SlotHeight)));
        }
    }

    /// <summary>卡片模板宽度 = 封面宽 × 悬停放大倍数（悬停时正好填满槽位，边缘不会被裁）。</summary>
    public double SlotWidth => _cardWidth * FluentCard.HoverScale;

    /// <summary>卡片模板高度 = 封面 × 悬停倍数 + 标题区。</summary>
    public double SlotHeight => _cardHeight * FluentCard.HoverScale + CardCaptionHeight;

    /// <summary>
    /// 标题左边距：封面在槽位里水平居中，左右各留 cardW×(HoverScale−1)/2；
    /// 标题文字补上这段，非悬停时就与封面左边缘对齐（以前文字贴槽位左边，比封面偏左）。
    /// </summary>
    public Thickness TitleMargin => new(_cardWidth * (FluentCard.HoverScale - 1) / 2, 0, 0, 0);

    /// <summary>封面下方标题区高度：标题行 26 + Spacing 2 + Padding 2。</summary>
    public const double CardCaptionHeight = 30;

    /// <summary>占位图上显示的首字（封面图还没到时可见）。</summary>
    public string Initial => string.IsNullOrEmpty(Title) ? "?" : Title[..1].ToUpperInvariant();

    /// <summary>主机提供的封面（boxart）；没取到就是 null，界面显示占位图。</summary>
    public ImageSource? BoxArt
    {
        get => _boxArt;
        set
        {
            if (ReferenceEquals(_boxArt, value))
            {
                return;
            }

            _boxArt = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BoxArt)));
        }
    }

    private bool _isRunning;

    /// <summary>主机的 currentgame 就是本应用 → 正在运行：卡片压暗 + 左上角三角角标。</summary>
    public bool IsRunning => _isRunning;

    public void SetRunning(bool running)
    {
        if (_isRunning == running) { return; }
        _isRunning = running;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeVisibility)));
    }

    private static readonly SolidColorBrush IdleBrush = new(Color.FromArgb(0xFF, 0x2A, 0x2A, 0x2A));
    private static readonly SolidColorBrush RunningBrush = new(Color.FromArgb(0xFF, 0x18, 0x18, 0x18));

    /// <summary>卡片底色：运行中的压暗（封面另有半透明黑色遮罩）。</summary>
    public SolidColorBrush CardBrush => _isRunning ? RunningBrush : IdleBrush;

    /// <summary>三角角标可见性。</summary>
    public Visibility BadgeVisibility => _isRunning ? Visibility.Visible : Visibility.Collapsed;


    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// /applist 探测结果的分类。调用方据此决定下一步：
/// 只有主机明确回 401 才允许走重新配对；网络/TLS 异常、pin 缺失、指纹不匹配都不能被当成"未配对"去自动配对。
/// </summary>
public enum AppListStatus
{
    /// <summary>拿到了应用列表（主机接受这个客户端证书，指纹校验也通过）。</summary>
    Ok,

    /// <summary>主机明确回 401（HTTP 401，或 HTTP 200 + XML status_code="401"）：主机不认这个客户端证书。</summary>
    Unpaired401,

    /// <summary>没有这台主机的证书指纹可校验（新主机，或升级前没有 pin 的老记录）。</summary>
    PinMissing,

    /// <summary>主机出示的证书与记录的指纹不一致（可能连到了另一台机器或主机重装了）。</summary>
    PinMismatch,

    /// <summary>连不上 / 超时 / 非指纹原因的 TLS 失败等网络层异常。</summary>
    NetworkError,

    /// <summary>主机返回了 401 之外的 HTTP/XML 错误。</summary>
    HostError,

    /// <summary>响应为空、不是可解析的 XML，或缺少 status_code。</summary>
    InvalidResponse,

    /// <summary>本机客户端证书/私钥不可用（不是网络问题，也不是主机未配对）。</summary>
    ClientIdentityError,
}

/// <summary>
/// 主机的 HTTP 接口（HTTPS 47984，带客户端证书）：目前只读应用列表。
/// 纯同步实现，调用方用 Task.Run 包一下，别卡 UI 线程。
/// </summary>
internal static class HostApi
{
    public sealed record AppListResult(
        bool Success,
        string Message,
        IReadOnlyList<AppEntry> Apps,
        int CurrentGame = 0,
        AppListStatus Status = AppListStatus.Ok,
        string Detail = "");

    /// <summary>
    /// 明文 HTTP 的 /serverinfo 里取主机名（不需要客户端证书），
    /// 配对成功后用来当卡片显示名；拿不到就返回 null（界面用地址）。
    /// </summary>
    public static async Task<string?> GetHostnameAsync(string host, int httpPort = 47989, int timeoutMs = 2500)
        => await ServerInfoFieldAsync(host, httpPort, "hostname", timeoutMs).ConfigureAwait(false);

    /// <summary>取 /serverinfo 里的 MAC（唤醒用）。</summary>
    public static async Task<string?> GetMacAsync(string host, int httpPort = 47989, int timeoutMs = 2500)
    {
        var mac = await ServerInfoFieldAsync(host, httpPort, "mac", timeoutMs).ConfigureAwait(false);
        if (IsValidMac(mac))
        {
            return mac;
        }

        // Sunshine 在主机有虚拟网卡 / 隧道网卡（例如 astral、VDD）时会返回
        // 00:00:00:00:00:00 —— 这时用 ARP 兜一次：局域网内可达就能拿到真实 MAC。
        var arp = await GetMacViaArpAsync(host).ConfigureAwait(false);
        return IsValidMac(arp) ? arp : null;
    }

    /// <summary>
    /// MAC 是否有效。全 0、全 FF、不是 6 段的一律视为无效
    /// （Sunshine 拿不到网卡 MAC 时会返回 00:00:00:00:00:00）。
    /// </summary>
    public static bool IsValidMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
        {
            return false;
        }

        var parts = mac.Split(new[] { ':', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6)
        {
            return false;
        }

        bool anyNonZero = false;
        bool allBroadcast = true;
        foreach (var part in parts)
        {
            if (!byte.TryParse(part, System.Globalization.NumberStyles.HexNumber, null, out var value))
            {
                return false;
            }

            if (value != 0)
            {
                anyNonZero = true;
            }

            if (value != 0xFF)
            {
                allBroadcast = false;
            }
        }

        return anyNonZero && !allBroadcast;
    }

    /// <summary>从 ARP 表取局域网主机 MAC（主机返回全 0 时的兜底）。只对 IPv4 有效。</summary>
    public static async Task<string?> GetMacViaArpAsync(string host)
    {
        try
        {
            System.Net.IPAddress? ip = null;
            if (System.Net.IPAddress.TryParse(host, out var direct))
            {
                ip = direct;
            }
            else
            {
                var addrs = await System.Net.Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                ip = addrs.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            }

            if (ip is null || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return null;
            }

            var mac = new byte[6];
            var len = mac.Length;
            var ipInt = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
            if (SendARP(ipInt, 0, mac, ref len) != 0 || len != 6)
            {
                return null;
            }

            return string.Join(":", mac.Select(b => b.ToString("X2")));
        }
        catch
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref int phyAddrLen);

    /// <summary>
    /// 明文 HTTP GET /serverinfo，取 <paramref name="tag"/> 标签里的文本
    /// （<c>&lt;tag&gt;…&lt;/tag&gt;</c>）。标签缺失或内容为空返回 null，
    /// 任何异常（超时、连接失败）吞掉后也返回 null。
    /// </summary>
    private static async Task<string?> ServerInfoFieldAsync(string host, int httpPort, string tag, int timeoutMs)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            var uid = Guid.NewGuid().ToString("N");
            var xml = await http.GetStringAsync(
                $"http://{host}:{httpPort}/serverinfo?uniqueid={uid}&uuid={uid}").ConfigureAwait(false);

            var open = $"<{tag}>";
            var close = $"</{tag}>";
            var start = xml.IndexOf(open, StringComparison.Ordinal);
            if (start < 0) { return null; }
            start += open.Length;
            var end = xml.IndexOf(close, start, StringComparison.Ordinal);
            if (end <= start) { return null; }
            var value = xml[start..end].Trim();
            return value.Length > 0 ? value : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>封面图：/appasset?asset=boxart。没有图时主机返回 404/HTML，这里按文件头判断。</summary>
    public static byte[]? GetBoxArt(string host, int appId, int httpsPort = 47984)
    {
        var baseDir = AppContext.BaseDirectory;
        var target = $"/appasset?appid={appId}&asset=boxart&index=0";

        if (!NativeTls.TryGetBytes(host, httpsPort, target,
                CredStore.CrtPath,
                CredStore.KeyPath,
                out var bytes, out _))
        {
            return null;
        }

        // PNG / JPEG 才当图片用，其它（404 的 XML/HTML）一律忽略，由界面画占位图
        var isPng = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        var isJpeg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
        return isPng || isJpeg ? bytes : null;
    }

    /// <summary>
    /// 让主机结束当前运行的应用（Sunshine /cancel）。
    /// 从应用卡片的"退出当前应用并结束串流"用；失败返回 false（可能本来就没在跑）。
    /// </summary>
    public static bool CancelRunningApp(string host, int httpsPort = 47984)
    {
        try
        {
            // 共享身份的唯一来源：不再有硬编码 uid 回退（换设备/换构建会变成另一台"未配对"客户端）。
            var uniqueId = CredStore.GetOrCreateUid();
            var query = $"uniqueid={Uri.EscapeDataString(uniqueId)}&uuid={Uri.EscapeDataString(uniqueId)}";

            return NativeTls.TryGet(host, httpsPort, "/cancel?" + query + "&clientname=" + Uri.EscapeDataString(Environment.MachineName),
                CredStore.CrtPath, CredStore.KeyPath, out _, out _);
        }
        catch
        {
            return false;
        }
    }
    /// <summary>
    /// 主机当前运行的应用 ID（HTTPS /serverinfo 的 currentgame）；空闲返回 0。
    /// 应用卡片用它显示"运行中"。
    /// </summary>
    public static int GetCurrentGame(string host, int httpsPort = 47984, string? expectedPin = null)
    {
        try
        {
            // 空串/空白绝不传给原生层（空 pin 一律失败关闭）；没有已验证的非空指纹就传 null 走持久指纹。
            expectedPin = string.IsNullOrWhiteSpace(expectedPin) ? null : expectedPin.Trim().ToLowerInvariant();

            // 共享身份的唯一来源：不再有硬编码 uid 回退（换设备/换构建会变成另一台"未配对"客户端）。
            var uniqueId = CredStore.GetOrCreateUid();
            var query = $"uniqueid={Uri.EscapeDataString(uniqueId)}&uuid={Uri.EscapeDataString(uniqueId)}";

            if (!NativeTls.TryGet(host, httpsPort, "/serverinfo?" + query, CredStore.CrtPath, CredStore.KeyPath,
                    out var body, out _, expectedPin: expectedPin))
            {
                return 0;
            }

            return int.TryParse(XDocument.Parse(body).Root?.Element("currentgame")?.Value, out var current)
                ? current
                : 0;
        }
        catch
        {
            return 0;
        }
    }
    /// <summary>
    /// 读取应用列表并给结果分类（见 <see cref="AppListStatus"/>）。
    /// <paramref name="expectedPin"/> 非空时只用于这一次探测的临时旧指纹（换 IP 的旧主机），
    /// 由 NativeTls.TryGet 逐请求校验，不写 hosts.json、不写全局覆盖；
    /// null 表示按 hosts.json 里该主机（host + HTTP 端口）的持久指纹严格校验。
    /// </summary>
    public static AppListResult GetAppList(string host, int httpsPort = 47984, string? expectedPin = null)
    {
        // 空串/空白绝不当作"临时指纹"传给原生层（空 pin 一律失败关闭，没有"未 pin 放行"）；
        // 只有调用方拿到了已验证的非空指纹才用 expectedPin，否则传 null 让 NativeTls 按
        // host + HTTP 端口查 hosts.json 的持久指纹（查不到就是缺 pin，失败关闭）。
        expectedPin = string.IsNullOrWhiteSpace(expectedPin) ? null : expectedPin.Trim().ToLowerInvariant();

        // 共享身份的唯一来源：不再有硬编码 uid 回退（换设备/换构建会变成另一台"未配对"客户端）。
        // 身份目录/uid 读取失败属于本机客户端身份问题，不能当成主机未配对或网络错误去触发配对。
        string uniqueId;
        string certPath;
        string keyPath;
        try
        {
            uniqueId = CredStore.GetOrCreateUid();
            certPath = CredStore.CrtPath;
            keyPath = CredStore.KeyPath;
        }
        catch (Exception ex)
        {
            return new AppListResult(
                false,
                "读取本机客户端配对身份失败：" + ex.Message,
                Array.Empty<AppEntry>(),
                0,
                AppListStatus.ClientIdentityError,
                ex.GetType().Name + ": " + ex.Message);
        }

        var query = $"uniqueid={Uri.EscapeDataString(uniqueId)}&uuid={Uri.EscapeDataString(uniqueId)}";

        if (!NativeTls.TryGet(host, httpsPort, "/applist?" + query, certPath, keyPath,
                out var body, out var error, expectedPin: expectedPin))
        {
            return ClassifyRequestFailure(host, error);
        }

        XDocument doc;
        try
        {
            // HTTP 2xx 但正文不是 XML（例如代理/门户页）：既不是未配对也不是应用列表。
            doc = XDocument.Parse(body);
        }
        catch (Exception ex)
        {
            return new AppListResult(
                false,
                "解析应用列表失败：" + ex.Message,
                Array.Empty<AppEntry>(),
                0,
                AppListStatus.InvalidResponse,
                Truncate(body, 300));
        }

        try
        {
            var root = doc.Root;
            var status = root?.Attribute("status_code")?.Value;
            if (string.IsNullOrWhiteSpace(status))
            {
                return new AppListResult(
                    false,
                    "主机的响应里没有 status_code，无法确认配对状态。",
                    Array.Empty<AppEntry>(),
                    0,
                    AppListStatus.InvalidResponse,
                    Truncate(body, 300));
            }

            if (status == "401")
            {
                // XML 里明确回 401（Sunshine 未配对/证书不被接受时的正常形态）→ 真未配对。
                return new AppListResult(
                    false,
                    "这台主机还没配对这个客户端：先在「配对」里走一次，再回来刷新。",
                    Array.Empty<AppEntry>(),
                    0,
                    AppListStatus.Unpaired401,
                    root?.Attribute("status_message")?.Value ?? string.Empty);
            }

            if (status != "200")
            {
                var message = root?.Attribute("status_message")?.Value ?? string.Empty;
                return new AppListResult(
                    false,
                    $"主机返回 {status} {message}".Trim(),
                    Array.Empty<AppEntry>(),
                    0,
                    AppListStatus.HostError,
                    Truncate(body, 300));
            }

            var apps = root!
                .Elements("App")
                .Select(app => new AppEntry(
                    int.TryParse(app.Element("ID")?.Value, out var id) ? id : 0,
                    app.Element("AppTitle")?.Value ?? "(未命名)",
                    int.TryParse(app.Element("IsHdrSupported")?.Value, out var hdr) && hdr != 0))
                .Where(app => app.Id > 0)
                // 保持主机返回的顺序：Sunshine 里应用可以拖拽排序，
                // 客户端再按名称排会和主机面板不一致
                .ToList();

            // 主机当前在跑哪个应用：/serverinfo 里的 currentgame（空闲时是 0）。
            // 用它给对应卡片打"运行中"标记（压暗 + 三角角标）。
            // 探测阶段临时借用的旧指纹只属于这次探测：查 currentgame 时一并带上，不去碰 hosts.json。
            var currentGame = GetCurrentGame(host, httpsPort, expectedPin);

            foreach (var app in apps)
            {
                app.SetRunning(currentGame != 0 && app.Id == currentGame);
            }

            var runningTitle = apps.FirstOrDefault(a => a.IsRunning)?.Title;
            var summary = apps.Count == 0
                ? "主机没有返回应用"
                : currentGame != 0
                    ? $"{apps.Count} 个应用 · 运行中：{runningTitle ?? currentGame.ToString()}"
                    : $"{apps.Count} 个应用";

            return new AppListResult(true, summary, apps, currentGame, AppListStatus.Ok);
        }
        catch (Exception ex)
        {
            return new AppListResult(
                false,
                "解析应用列表失败：" + ex.Message,
                Array.Empty<AppEntry>(),
                0,
                AppListStatus.InvalidResponse,
                Truncate(body, 300));
        }
    }

    /// <summary>
    /// 把 NativeTls.TryGet 的失败原因归类成可区分的状态。
    /// 关键约定：
    ///   - 只有 HTTP 401（"http status 401"）或下面 XML status_code=401 才算"未配对"；
    ///   - 缺 pin（"no pinned certificate for host (pair it first)"）与指纹不匹配（"certificate pin mismatch"）
    ///     属于指纹异常，绝不能被当成未配对；
    ///   - 其余（connect failed / TLS handshake / 读响应失败 / 其它 HTTP 状态 / 本机证书）各自归类、绝不触发配对。
    /// </summary>
    private static AppListResult ClassifyRequestFailure(string host, string error)
    {
        var raw = (error ?? string.Empty).Trim();
        var lower = raw.ToLowerInvariant();
        var apps = Array.Empty<AppEntry>();

        // 必须整串相等：只有原生层明确返回 "http status 401" 才算 HTTP 401，
        // 不能在 "http status 4010" 或其它含 401 的错误文本里误判。
        if (string.Equals(raw, "http status 401", StringComparison.OrdinalIgnoreCase))
        {
            // pairtls 检查了 HTTP 状态行：401 是主机明确拒绝这个客户端证书（主机在线且指纹校验已通过）。
            return new AppListResult(
                false,
                "这台主机还没配对这个客户端：先在「配对」里走一次，再回来刷新。",
                apps,
                0,
                AppListStatus.Unpaired401,
                raw);
        }

        if (lower.Contains("certificate pin mismatch", StringComparison.Ordinal))
        {
            return new AppListResult(
                false,
                $"{host} 出示的主机证书与记录的指纹不一致（可能连到了另一台机器，或主机重装了），出于安全不会自动配对。",
                apps,
                0,
                AppListStatus.PinMismatch,
                raw);
        }

        if (lower.Contains("no pinned certificate", StringComparison.Ordinal))
        {
            return new AppListResult(
                false,
                $"{host} 还没有记录主机证书指纹，无法确认它的身份，不会自动信任新指纹。",
                apps,
                0,
                AppListStatus.PinMissing,
                raw);
        }

        // 其它 HTTP 非 2xx（原生错误整串以 "http status <code>" 开头）：如实报主机错误，不算未配对。
        const string httpPrefix = "http status ";
        if (lower.StartsWith(httpPrefix, StringComparison.Ordinal))
        {
            var tail = raw[httpPrefix.Length..].Trim();
            var digits = new string(tail.TakeWhile(char.IsDigit).ToArray());
            if (digits.Length == 3 && digits.Length == tail.Length)
            {
                return new AppListResult(
                    false,
                    $"主机返回 HTTP {digits}：{raw}",
                    apps,
                    0,
                    AppListStatus.HostError,
                    raw);
            }
        }

        // 本机客户端证书/私钥的问题（缺失、损坏、不匹配）：不是网络问题，也不是未配对。
        if (lower.Contains("load client certificate", StringComparison.Ordinal) ||
            lower.Contains("load client key", StringComparison.Ordinal) ||
            lower.Contains("load client cert", StringComparison.Ordinal))
        {
            return new AppListResult(
                false,
                $"本机的客户端证书/私钥不可用：{raw}",
                apps,
                0,
                AppListStatus.ClientIdentityError,
                raw);
        }

        // 其余一律算网络/传输/TLS 异常（connect failed、TLS handshake、read response、DLL 缺失等）。
        return new AppListResult(false, $"连不上 {host}：{raw}", apps, 0, AppListStatus.NetworkError, raw);
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max];
    }

    // ---------------- 主机显示缩放（Sunshine 扩展：/display-scale*，47984 + 客户端证书） ----------------

    private static (string Cert, string Key) ScaleCredentials() => (
        CredStore.CrtPath,
        CredStore.KeyPath);

    /// <summary>
    /// 读取主机当前显示器的缩放信息：GET /display-scale-options。
    /// 主机不支持、未配对或连不上时返回 null。
    /// </summary>
    public static DisplayScaleInfo? GetDisplayScale(
        string host, string? displayName = null, string? deviceId = null, int httpsPort = 47984)
    {
        var (cert, key) = ScaleCredentials();

        var target = "/display-scale-options";
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            query.Add("display_name=" + Uri.EscapeDataString(displayName));
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            query.Add("device_id=" + Uri.EscapeDataString(deviceId));
        }

        if (query.Count > 0)
        {
            target += "?" + string.Join("&", query);
        }

        if (!NativeTls.TryGet(host, httpsPort, target, cert, key, out var json, out _))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("status_code", out var code) &&
                code.ValueKind == JsonValueKind.Number && code.GetInt32() != 200)
            {
                return null;
            }

            return new DisplayScaleInfo(
                ReadString(root, "display_name"),
                ReadString(root, "device_id"),
                ReadString(root, "friendly_name", ReadString(root, "display_name")),
                ReadBool(root, "is_primary"),
                ReadInt(root, "current_scale_percent"),
                ReadInt(root, "recommended_scale_percent"),
                ReadInts(root, "supported_scale_percents"),
                ReadBool(root, "scale_set_supported"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 设置主机显示缩放：POST /display-scale（JSON：scale_percent，可选 display_name / device_id）。
    /// 成功后通常立即生效（不需要重连），主机要求重启显示时 RestartRequired 为 true。
    /// </summary>
    public static DisplayScaleResult SetDisplayScale(
        string host, int percent, string? displayName = null, string? deviceId = null, int httpsPort = 47984)
    {
        var (cert, key) = ScaleCredentials();

        var payload = new System.Text.Json.Nodes.JsonObject { ["scale_percent"] = percent };
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            payload["display_name"] = displayName;
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            payload["device_id"] = deviceId;
        }

        if (!NativeTls.TryPostJson(host, httpsPort, "/display-scale", payload.ToJsonString(),
                cert, key, out var json, out var requestError))
        {
            return new DisplayScaleResult(
                false, null, null, Array.Empty<int>(), false, false,
                string.IsNullOrWhiteSpace(requestError) ? "请求主机失败" : requestError, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            return new DisplayScaleResult(
                ReadBool(root, "success"),
                ReadInt(root, "previous_scale_percent"),
                ReadInt(root, "current_scale_percent"),
                ReadInts(root, "supported_scale_percents"),
                ReadBool(root, "restart_required"),
                ReadBool(root, "effective_immediately"),
                ReadString(root, "status_message", "OK"),
                ReadString(root, "error_code"));
        }
        catch
        {
            return new DisplayScaleResult(
                false, null, null, Array.Empty<int>(), false, false, "解析主机响应失败", null);
        }
    }

    private static string ReadString(JsonElement element, string name, string fallback = "")
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static int? ReadInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    private static bool ReadBool(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) &&
           (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) &&
           value.GetBoolean();

    private static int[] ReadInts(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<int>();
        }

        var list = new List<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number)
            {
                list.Add(item.GetInt32());
            }
        }

        return list.ToArray();
    }
}

/// <summary>主机显示器缩放信息（GET /display-scale-options）。</summary>
internal sealed record DisplayScaleInfo(
    string DisplayName,
    string DeviceId,
    string FriendlyName,
    bool IsPrimary,
    int? CurrentScalePercent,
    int? RecommendedScalePercent,
    int[] SupportedScalePercents,
    bool ScaleSetSupported)
{
    /// <summary>主机是否允许通过接口设置缩放（Sunshine 扩展支持且返回了档位）。</summary>
    public bool IsAvailable => ScaleSetSupported && SupportedScalePercents.Length > 0;
}

/// <summary>设置显示缩放的结果（POST /display-scale）。</summary>
internal sealed record DisplayScaleResult(
    bool Success,
    int? PreviousScalePercent,
    int? CurrentScalePercent,
    int[] SupportedScalePercents,
    bool RestartRequired,
    bool EffectiveImmediately,
    string StatusMessage,
    string? ErrorCode);
