using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MoonlightWinUI;

/// <summary>
/// 串流参数，持久化到 exe 同目录的 settings.json（和 creds 放一起，随应用目录走）。
/// 只在建立连接时读取；连接中的串流不受影响。
/// </summary>
public sealed class StreamSettings
{
    public int Width { get; set; } = 1920;

    public int Height { get; set; } = 1080;

    public int Fps { get; set; } = 60;

    public int BitrateKbps { get; set; } = 20000;

    // ---- 以下与 Qt 版（moonlight-qt）的设置项同名/同义 ----

    /// <summary>Qt: windowmode —— false=窗口，true=全屏。</summary>
    public bool FullScreen { get; set; }

    /// <summary>Qt: swapmousebuttons —— 交换鼠标左右键。</summary>
    public bool SwapMouseButtons { get; set; }

    /// <summary>Qt: reversescroll —— 反转滚轮方向。</summary>
    public bool ReverseScroll { get; set; }

    /// <summary>隐藏远程光标：主机不再把光标画进视频，改由本地光标显示（Parsec 式）。</summary>
    public bool HideRemoteCursor { get; set; }

    /// <summary>同步剪贴板图片（PNG，≤64KB）；关闭后只同步文本。默认开。</summary>
    public bool ClipboardImageSync { get; set; } = true;

    /// <summary>窗口材质：0=Mica 1=Mica Alt 2=Acrylic 3=无（主窗口和串流窗口共用）。</summary>
    public int BackdropKind { get; set; }

    /// <summary>应用卡片行数：1 = 单行，2 = 双行（默认）。</summary>
    public int AppCardRows { get; set; } = 2;

    /// <summary>性能浮窗透明度（0.2–1.0）。</summary>
    public double OverlayOpacity { get; set; } = 1.0;

    /// <summary>性能浮窗位置：0 左上 / 1 上中 / 2 右上 / 3 左下 / 4 下中 / 5 右下。</summary>
    public int OverlayPosition { get; set; }

    /// <summary>四角位置的排版：true=单行，false=多行（上下中间恒为单行，左右中间恒为多行）。</summary>
    public bool OverlayCornerSingleLine { get; set; } = true;

    /// <summary>性能浮窗显示项目位掩码：1 FPS / 2 编码 / 4 解码耗时 / 8 网络延迟 / 16 丢包 / 32 码率。</summary>
    public int OverlayItems { get; set; } = 0x7F;   // bit6 = 分辨率

    /// <summary>Qt: showperfoverlay —— 串流窗口顶部显示性能浮窗（fps/编解码/延时/丢包/码率）。</summary>
    public bool ShowPerformanceOverlay { get; set; } = true;

    /// <summary>Qt: keepawake —— 串流时阻止系统休眠/熄屏（默认开，和 Qt 一致）。</summary>
    public bool KeepAwake { get; set; } = true;

    /// <summary>Qt: quitAppAfter —— 串流结束后退出应用。</summary>
    public bool QuitAfterStream { get; set; }

    /// <summary>兼容旧配置的 Xbox 手柄开关（XInput 兼容控制器）；运行时统一经 <see cref="GamepadEnabled"/> 读写。默认开。</summary>
    public bool XboxGamepadEnabled { get; set; } = true;

    /// <summary>兼容旧配置的 DualSense / DualShock 手柄开关；运行时统一经 <see cref="GamepadEnabled"/> 读写。默认开。</summary>
    public bool DualSenseGamepadEnabled { get; set; } = true;

    /// <summary>统一手柄开关：任一旧开关开启即启用所有手柄（Xbox、DualSense / DualShock），两者都关才关闭。
    /// 不单独持久化，读取旧两值的 OR、写入同时设置旧两值；默认开，下次串流生效。</summary>
    [JsonIgnore]
    public bool GamepadEnabled
    {
        get => XboxGamepadEnabled || DualSenseGamepadEnabled;
        set
        {
            XboxGamepadEnabled = value;
            DualSenseGamepadEnabled = value;
        }
    }

    /// <summary>旧版（1.1.80.1）的「DualSense 以 Xbox 模式串流」布尔开关，仅作为迁移来源保留：
    /// 旧 settings.json 里为 true 时，Normalized() 会在 <see cref="VirtualGamepadMode"/> 缺失时迁移为 Xbox 360。
    /// 新偏好 VirtualGamepadMode 一旦写入（包括显式选择自动识别）就优先，不再读这个旧字段。</summary>
    public bool DualSenseAsXboxMode { get; set; }

    /// <summary>虚拟手柄类型（<see cref="GamepadMode"/>：0 自动识别 / 1 Xbox 360 / 2 DualShock 4 / 3 DualSense）。
    /// null = 新偏好尚未写入：仅此时按旧 DualSenseAsXboxMode 迁移；有值后始终以新偏好为准，不再反复覆盖。
    /// 持久化；下次开始串流生效。</summary>
    public GamepadMode? VirtualGamepadMode { get; set; }

    /// <summary>是否记录诊断日志（app.log / childdiag.log / native diag）。关掉可减少磁盘写入。</summary>
    /// <summary>
    /// 主机推来的文件超过这个大小（MB）就整批丢弃；0 = 不限制。
    /// 大文件在临时目录里落盘 + 传完才能粘贴，超过这条线基本没有使用价值，直接忽略更省事。
    /// </summary>
    public int FileTransferMaxMb { get; set; } = 1024;

    /// <summary>文件传输成功时是否弹提示（"已通知主机可粘贴 / 主机发来文件"）。超限丢弃提示不受此开关影响。</summary>
    public bool FileTransferNotifySuccess { get; set; } = true;

    /// <summary>诊断日志镜像目录（空 = 默认 %LOCALAPPDATA%）。排障时指向对方可读的共享路径。</summary>
    public string LogDir { get; set; } = string.Empty;

    public bool EnableLogging { get; set; } = true;

    /// <summary>
    /// Qt: absoluteMouseMode —— 真：发绝对坐标（光标和主机严格同步、不受主机指针加速影响）；
    /// 关：发相对增量（少数游戏需要）。
    /// </summary>
    public bool AbsoluteMouse { get; set; } = true;

    /// <summary>捕获策略：0 自动、1 强制、2 禁止。旧设置默认自动。</summary>
    public int PointerCaptureMode { get; set; }

    /// <summary>指针锁定（游戏内）时的相对位移倍率：1.0 = 原始，调小可抵消主机的鼠标加速。</summary>
    public double MouseSensitivity { get; set; } = 1.0;

    /// <summary>编码偏好（native MS_SetVideoCodec）：0=自动，1=H264，2=HEVC，3=AV1，4=PyroWave。</summary>
    public int Codec { get; set; }

    /// <summary>HDR 模式（native MS_SetHdrMode）：0=SDR，1=HDR10/PQ，2=HLG。
    /// 非 0 时声明 HEVC Main10 并让主机按 HDR 编码；渲染层 P010 已支持，HDR 交换链待接入。</summary>
    public int HdrMode { get; set; }

    /// <summary>当前主机的 HTTP 端口（Sunshine 默认 47989）。非 47989 的主机必须用它算 HTTPS/RTSP。</summary>
    public int HostPort { get; set; } = 47989;

    /// <summary>当前主机的证书 SHA256（配对时记录）。非空时连接会校验对端证书，防止连到同域名下的另一台机器。</summary>
    public string HostCertSha256 { get; set; } = string.Empty;

    /// <summary>用户自定义的分辨率（"宽x高"），下拉框里追加显示。</summary>
    public List<string> CustomResolutions { get; set; } = new();

    public static readonly (int Width, int Height)[] Resolutions =
    {
        (1280, 720),
        (1600, 900),
        (1920, 1080),
        (2560, 1440),
        (3840, 2160),
    };

    /// <summary>用户自定义刷新率（Hz），下拉框里追加显示。</summary>
    public List<int> CustomRefreshRates { get; set; } = new();

    public static readonly int[] RefreshRates = { 30, 60, 90, 120, 144, 165, 180, 240, 360 };

    // 和 hosts.json 一样放到 %LOCALAPPDATA%：Program Files 下写不进去
    public static string FilePath => Path.Combine(AppDataStore.PrimaryDir, "settings.json");

    public static StreamSettings Load()
    {
        var existing = AppDataStore.FindExisting("settings.json");
        if (existing is not null)
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<StreamSettings>(File.ReadAllText(existing));
                if (loaded is not null)
                {
                    return loaded.Normalized();
                }
            }
            catch
            {
                // 配置坏了就用默认值，不至于起不来
            }
        }

        return new StreamSettings();
    }

    /// <summary>设置被保存时触发；串流窗口用它实时跟随材质等改动。</summary>
    public static event Action<StreamSettings>? Saved;

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            AppDataStore.TryWrite("settings.json", json);
        }
        catch
        {
            // 序列化失败不影响内存里的设置
        }

        try { Saved?.Invoke(this); } catch { }
    }

    public StreamSettings Clone() => (StreamSettings)MemberwiseClone();

    /// <summary>把手工改坏的 settings.json 拉回可用范围。</summary>
    public StreamSettings Normalized()
    {
        if (PointerCaptureMode is < 0 or > 2) PointerCaptureMode = 0;
        if (MouseSensitivity is < 0.2 or > 3.0)
        {
            MouseSensitivity = 1.0;
        }

        // 旧版默认显示项是 0x3F（不含分辨率 bit6），升级成 0x7F
        if (OverlayItems == 0x3F)
        {
            OverlayItems = 0x7F;
        }

        if (Width < 320 || Height < 200)
        {
            Width = 1920;
            Height = 1080;
        }

        // 上限放到 500：主机能编多少由主机决定，客户端不再替它限流
        if (Fps < 10 || Fps > 500)
        {
            Fps = 60;
        }

        BitrateKbps = Math.Clamp(BitrateKbps, 1000, 1000000);
        Codec = Math.Clamp(Codec, 0, 4);
        FileTransferMaxMb = Math.Clamp(FileTransferMaxMb, 0, 1048576);

        // 手柄开关统一：旧配置只开其中一个时，任一开启即启用所有手柄，并把两个兼容字段归一为一致；
        // 两个都关时保持关闭。只归一手柄开关，不改虚拟手柄类型。
        var gamepadEnabled = GamepadEnabled;
        GamepadEnabled = gamepadEnabled;

        // 虚拟手柄类型：仅当新偏好缺失（旧配置升级）时才从旧布尔迁移：DualSenseAsXboxMode=true → Xbox 360，否则自动识别。
        // 迁移后新偏好始终非 null：之后即使旧布尔仍为 true，也不会再覆盖用户显式选择的新偏好（含显式「自动识别」）。
        if (VirtualGamepadMode is null)
        {
            VirtualGamepadMode = DualSenseAsXboxMode ? GamepadMode.Xbox360 : GamepadMode.Auto;
        }
        else if (!Enum.IsDefined(typeof(GamepadMode), VirtualGamepadMode.Value))
        {
            VirtualGamepadMode = GamepadMode.Auto;   // 非法值回自动识别
        }

        return this;
    }

    public override string ToString() => $"{Width}×{Height}@{Fps} · {BitrateKbps / 1000.0:F0} Mbps";
}
