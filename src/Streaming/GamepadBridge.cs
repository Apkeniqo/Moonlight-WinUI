using System;
using System.Runtime.InteropServices;

namespace MoonlightWinUI;

/// <summary>
/// 手柄原生桥（mlrender.dll 的 MS_Gamepad* 导出，实现在 native/mlsession.cpp）。
/// 只做 P/Invoke 转发与参数边界保护，不做输入路由；路由/设备采集在 GamepadRouter / SdlGamepad。
///
/// 约定：
///   * 槽位 0..3；mask 是本轮全部活动槽位图（bit(slot) = 1 &lt;&lt; slot）。
///   * Arrival / Send / Touch 返回 0 成功；-1 未连接、已断开或正在停止（不触碰 MLC）；
///     -2 参数非法（如槽位越界、触摸 kind/finger 非法）；其它非 0 为 MLC 原始错误码。
///   * 重连（MS_Start）清空四槽、活跃位图与反馈；停流清空四槽；拔出（mask 该位 1→0）只清该槽。
///     清空都会把该槽标记为“有更新”，下一次 TakeFeedback 返回 true 且四值为 0，用于停震。
///   * 找不到导出/旧 DLL 时让 P/Invoke 异常正常抛出，由调用方（窗口/路由的统一捕获）降级和记录，
///     本类不吞异常（尤其 SetLaunchMask/SetLaunchOptions 必须让调用方看出旧 DLL 缺导出）。
///   * 新增高级反馈（自适应扳机 / RGB LED / 体感请求与上行 / 电池上行）与 PCM 端点封装对旧 DLL 兼容：
///     旧 DLL 缺这些新导出时捕获 EntryPointNotFoundException 并降级（poll 返回 false、send 返回 -3、PCM 查询返回 0/空操作）；
///     旧接口与震动路径的行为完全不变。能力位（ACCEL/GYRO/BATTERY_STATE/RGB_LED 以及仅 Ds5PcmAdvertiseMask 位就绪后的 DS5_HAPTICS_PCM）
///     由上层按真实设备/真实能力决定并随 Arrival 上报，本类不修改 caps，也不宣称任何能力。
///   * 启动选项：SetLaunchOptions(mask, mode) 一次设置活动位图与虚拟手柄类型偏好，原生在 MS_Start
///     开头整体快照，供本次会话 /launch、/resume 及全部重试使用；MS_Start 之后再改只影响下一会话。
///     mode：0 自动（查询串完全省略 gamepad 参数）、1 Xbox360、2 DualShock4、3 DualSense；
///     非法 mode 按自动。旧的 SetLaunchMask(mask) 保留，等价于 SetLaunchOptions(mask, 0)（清偏好）。
/// </summary>
internal static class GamepadBridge
{
    private const string NativeDll = "mlrender.dll";

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MS_GamepadSetLaunchMask(int mask);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MS_GamepadSetLaunchOptions(int mask, int mode);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadIsConnected();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadArrival(int slot, int mask, int type, int buttons, int caps);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadSend(int slot, int mask, int buttons,
        int lt, int rt, int lx, int ly, int rx, int ry);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadTouch(int slot, int kind, int finger,
        float x, float y, float pressure);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadTakeFeedback(int slot,
        out int low, out int high, out int left, out int right);

    // ---- 高级反馈（native/gamepad_effects.inl，由 mlsession.cpp 包含并导出） ----
    private const int EffectsPayloadSize = 10;
    private static volatile bool s_effectsUnavailable;

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadTryTakeAdaptiveTriggers(int slot,
        out byte eventFlags, out byte typeLeft, out byte typeRight, [Out] byte[] left, [Out] byte[] right);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadTryTakeControllerLED(int slot,
        out byte r, out byte g, out byte b);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadTryTakeMotionRequest(int slot,
        out byte motionType, out ushort reportRateHz);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadSendMotion(int slot, int motionType, float x, float y, float z);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MS_GamepadSendBattery(int slot, int batteryState, int batteryPercentage);

    // ---- 真实 USB DualSense/Edge PCM 触觉端点（native/ds5_pcm.inl，由 mlsession.cpp 包含并导出） ----
    private static volatile bool s_pcmUnavailable;

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern void DS5PCM_SetSlot(int slot, [MarshalAs(UnmanagedType.LPWStr)] string? hidPath);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void DS5PCM_SetEnabled(int enabled);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint DS5PCM_GetReadyMask();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint DS5PCM_GetAdvertiseMask();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint DS5PCM_GetStatus(int slot);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void DS5PCM_Shutdown();

    /// <summary>MLC 输入流就绪且未进入停止/断开时为 true；为 false 时 Send/Arrival/Touch 返回 -1。</summary>
    public static bool IsConnected => MS_GamepadIsConnected() != 0;

    /// <summary>
    /// 旧入口（保留）：上报启动前（StartStream 之前）的活动手柄位图，原生在 MS_Start 内快照，
    /// /launch 与 /resume 的 remoteControllersBitmap 和 gcmap 都用这份快照。低 4 位有效。
    /// 同时把手柄类型偏好清回自动（等价于 SetLaunchOptions(mask, 0)）。
    /// </summary>
    public static void SetLaunchMask(int mask)
    {
        MS_GamepadSetLaunchMask(mask & 0x0F);
    }

    /// <summary>
    /// 启动前（StartStream 之前）一次设置活动手柄位图与虚拟手柄类型偏好；原生把 mask（低 4 位）
    /// 与规范化后的 mode 作为一个整体原子快照，供本会话 /launch、/resume 及全部重试使用。
    /// mode：0 自动、1 Xbox360、2 DualShock4、3 DualSense；其它值（含负数、越界）按自动 0。
    /// 自动时 /launch、/resume 完全省略 gamepad 参数；手动时即使 mask=0 也追加
    /// &amp;gamepad=x360|ds4|ds5，覆盖开局无手柄、串流中热插拔的情况。每次调用整体覆盖上一次设置。
    /// </summary>
    public static void SetLaunchOptions(int mask, int mode)
    {
        MS_GamepadSetLaunchOptions(mask & 0x0F, mode);
    }

    /// <summary>控制器到达：type = LI_CTYPE_*，buttons = Limelight 按钮位，caps = LI_CCAP_*。</summary>
    public static int Arrival(int slot, int mask, int type, int buttons, int caps)
    {
        return MS_GamepadArrival(slot, mask, type, buttons, caps);
    }

    /// <summary>手柄状态：lt/rt 0..255，lx/ly/rx/ry 为 short（Y 正朝上）。</summary>
    public static int Send(int slot, int mask, int buttons, int lt, int rt,
        int lx, int ly, int rx, int ry)
    {
        return MS_GamepadSend(slot, mask, buttons, lt, rt, lx, ly, rx, ry);
    }

    /// <summary>
    /// 手柄触摸板：kind = LI_TOUCH_EVENT_DOWN(1)/UP(2)/MOVE(3)/CANCEL(4)，
    /// finger = 0/1（作为 pointerId），x/y/pressure 为 0..1 归一化（原生会 clamp）。
    /// </summary>
    public static int Touch(int slot, int kind, int finger, float x, float y, float pressure)
    {
        return MS_GamepadTouch(slot, kind, finger, x, y, pressure);
    }

    /// <summary>
    /// 取某槽反馈。只有自上次读取后有更新才返回 true（值变化、0 值停震、重连/拔出清空都算更新）；
    /// 四值为该槽最新值：low/high = 普通马达左右（0..65535），left/right = 左右扳机（0..65535）。
    /// 即使返回 false 也会写出该槽最新值；槽位非法时四值为 0 并返回 false。
    /// </summary>
    public static bool TakeFeedback(int slot, out int low, out int high, out int left, out int right)
    {
        low = 0;
        high = 0;
        left = 0;
        right = 0;
        if (slot < 0 || slot > 3)
        {
            return false;
        }

        return MS_GamepadTakeFeedback(slot, out low, out high, out left, out right) != 0;
    }

    /// <summary>
    /// 取某槽最新自适应扳机配置（主机 setAdaptiveTriggers，按 flags 合并后的事件）。
    /// 返回 true 时：eventFlags 为自上次取走后变化的侧位（0x08 左、0x04 右，可能同时置位）；
    /// typeLeft/typeRight 与 left/right（各 10 字节）为该槽当前完整状态，未变化的另一侧保留旧值；
    /// 某侧关闭（type=0、payload 全零）也会带该侧位投递，不丢单侧与关闭。false 时各值为 0、两数组仍为非 null 的 10 字节全零。
    /// 每次 true 应把 eventFlags 对应侧应用到真实 DS5/Edge（仅真实设备），例如 SDL DS5 raw report 的 byte0=eventFlags。
    /// 线程安全、不阻塞；重连/拔出/停流后 pending 与状态清空；旧 DLL 缺导出返回 false。
    /// </summary>
    public static bool TryTakeAdaptiveTriggers(int slot, out byte eventFlags, out byte typeLeft, out byte typeRight,
        out byte[] left, out byte[] right)
    {
        eventFlags = 0;
        typeLeft = 0;
        typeRight = 0;
        left = new byte[EffectsPayloadSize];
        right = new byte[EffectsPayloadSize];
        if (slot < 0 || slot > 3 || s_effectsUnavailable)
        {
            return false;
        }

        try
        {
            return MS_GamepadTryTakeAdaptiveTriggers(slot, out eventFlags, out typeLeft, out typeRight, left, right) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            s_effectsUnavailable = true;
            eventFlags = 0;
            typeLeft = 0;
            typeRight = 0;
            Array.Clear(left, 0, left.Length);
            Array.Clear(right, 0, right.Length);
            return false;
        }
    }

    /// <summary>
    /// 取某槽最新 RGB LED 设置（主机 setControllerLED）。有更新返回 true 并清 pending；false 时 r/g/b 为 0。
    /// 同槽多次更新合并为最新值。线程安全、不阻塞；重连/拔出/停流清空；旧 DLL 缺导出返回 false。
    /// </summary>
    public static bool TryTakeControllerLed(int slot, out byte r, out byte g, out byte b)
    {
        r = 0;
        g = 0;
        b = 0;
        if (slot < 0 || slot > 3 || s_effectsUnavailable)
        {
            return false;
        }

        try
        {
            return MS_GamepadTryTakeControllerLED(slot, out r, out g, out b) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            s_effectsUnavailable = true;
            r = 0;
            g = 0;
            b = 0;
            return false;
        }
    }

    /// <summary>
    /// 取某槽一条主机体感上报请求（setMotionEventState）。motionType：1=accel、2=gyro；reportRateHz=0 表示停止该传感器。
    /// 每次只返回一条“变化的请求”；同槽 accel 与 gyro 可各自 pending，调用方应循环取到 false 为止（同类型合并为最新速率）。
    /// 收到非 0 请求才按速率上报对应传感器，收到 0/拔出/断流停止。线程安全、不阻塞；旧 DLL 缺导出返回 false。
    /// </summary>
    public static bool TryTakeMotionRequest(int slot, out byte motionType, out ushort reportRateHz)
    {
        motionType = 0;
        reportRateHz = 0;
        if (slot < 0 || slot > 3 || s_effectsUnavailable)
        {
            return false;
        }

        try
        {
            return MS_GamepadTryTakeMotionRequest(slot, out motionType, out reportRateHz) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            s_effectsUnavailable = true;
            motionType = 0;
            reportRateHz = 0;
            return false;
        }
    }

    /// <summary>
    /// 上报体感样本：motionType 1=accel（m/s²，含重力），2=gyro（deg/s），x/y/z 按 SDL 轴向，必须是有限浮点。
    /// 仅在对应主机请求有效（最近请求速率 &gt; 0）时调用。返回 0 成功、-1 未连接/停止、-2 参数非法、
    /// -3 旧 DLL 缺导出（本类本地返回）、其它非 0 为 MLC 原始返回码（如 -5501 主机不支持）。
    /// </summary>
    public static int SendControllerMotion(int slot, int motionType, float x, float y, float z)
    {
        if (slot < 0 || slot > 3 || (motionType != 1 && motionType != 2)
            || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            return -2;
        }
        if (s_effectsUnavailable)
        {
            return -3;
        }

        try
        {
            return MS_GamepadSendMotion(slot, motionType, x, y, z);
        }
        catch (EntryPointNotFoundException)
        {
            s_effectsUnavailable = true;
            return -3;
        }
    }

    /// <summary>
    /// 上报电池状态：batteryState 0=UNKNOWN、1=NOT_PRESENT、2=DISCHARGING、3=CHARGING、4=NOT_CHARGING、5=FULL；
    /// batteryPercentage 为 0..100，-1 或 0xFF 表示未知。仅真实有电池能力的设备调用；主机不支持时 MLC 返回 -5501。
    /// 返回码同 SendControllerMotion（0 成功、-1 未连接、-2 非法、-3 旧 DLL 缺导出、其它为 MLC 原始码）。
    /// </summary>
    public static int SendControllerBattery(int slot, int batteryState, int batteryPercentage)
    {
        if (slot < 0 || slot > 3 || batteryState < 0 || batteryState > 5)
        {
            return -2;
        }
        if (batteryPercentage != -1 && batteryPercentage != 0xFF
            && (batteryPercentage < 0 || batteryPercentage > 100))
        {
            return -2;
        }
        if (s_effectsUnavailable)
        {
            return -3;
        }

        try
        {
            return MS_GamepadSendBattery(slot, batteryState, batteryPercentage);
        }
        catch (EntryPointNotFoundException)
        {
            s_effectsUnavailable = true;
            return -3;
        }
    }

    /// <summary>
    /// 登记/更新某槽真实 USB DualSense/Edge 的 PCM 触觉输出端点（HID 设备接口路径，来自 SDL_GetGamepadPath 的 .NET 字符串）。
    /// slot 0..3；hidPath 为 null 或空串表示清槽；非法 slot 忽略。字符集为 Unicode（LPWStr → native const wchar_t*）。
    /// 仅上层在真实 DS5/Edge 且有效 DS5 身份模式时登记，切换/拔出/停流时清槽；本方法不宣称 PCM 能力。
    /// 旧 DLL 缺 DS5PCM_SetSlot 导出时静默降级（不抛出）；其它异常沿用既有桥的传播方式。
    /// </summary>
    public static void SetDs5PcmSlot(int slot, string? hidPath)
    {
        if (slot < 0 || slot > 3 || s_pcmUnavailable)
        {
            return;
        }

        try
        {
            DS5PCM_SetSlot(slot, string.IsNullOrEmpty(hidPath) ? null : hidPath);
        }
        catch (EntryPointNotFoundException)
        {
            s_pcmUnavailable = true;
        }
    }

    /// <summary>启用/停用 PCM 触觉输出（native 异步打开/关闭 WASAPI 端点）；幂等、非阻塞。旧 DLL 缺导出时静默降级。</summary>
    public static void SetDs5PcmEnabled(bool enabled)
    {
        if (s_pcmUnavailable)
        {
            return;
        }

        try
        {
            DS5PCM_SetEnabled(enabled ? 1 : 0);
        }
        catch (EntryPointNotFoundException)
        {
            s_pcmUnavailable = true;
        }
    }

    /// <summary>
    /// 当前物理 PCM 端点就绪位图（int，低 4 位对应槽 0..3）：仅表示 enabled + 槽绑定有效 USB DS5/Edge 端点已打开，不含主机协商。
    /// 用于握手门控/诊断；是否可向主机通告能力请用 <see cref="Ds5PcmAdvertiseMask"/>。
    /// 旧 DLL 缺 DS5PCM_GetReadyMask 导出时降级返回 0，不抛出。
    /// </summary>
    public static int Ds5PcmReadyMask
    {
        get
        {
            if (s_pcmUnavailable)
            {
                return 0;
            }

            try
            {
                return (int)(DS5PCM_GetReadyMask() & 0x0F);
            }
            catch (EntryPointNotFoundException)
            {
                s_pcmUnavailable = true;
                return 0;
            }
        }
    }

    /// <summary>
    /// 可供主机通告的 PCM 位图（int，低 4 位对应槽 0..3）= native 的 “物理 ready 且本次连接已协商主机支持” 掩码。
    /// 上层仅当某槽 bit 为 1 且设备为真实 DS5/Edge、身份模式有效时，才在该槽 Arrival caps 中加
    /// LI_CCAP_DS5_HAPTICS_PCM(0x200)；位变化/失活/切模式/拔出时重新上报 Arrival 撤下。native 异步就绪且协商完成自动置位。
    /// 旧 DLL 缺 DS5PCM_GetAdvertiseMask 导出时降级返回 0，不抛出。
    /// </summary>
    public static int Ds5PcmAdvertiseMask
    {
        get
        {
            if (s_pcmUnavailable)
            {
                return 0;
            }

            try
            {
                return (int)(DS5PCM_GetAdvertiseMask() & 0x0F);
            }
            catch (EntryPointNotFoundException)
            {
                s_pcmUnavailable = true;
                return 0;
            }
        }
    }

    /// <summary>
    /// PCM 诊断状态（native DS5PCM_GetStatus）：0x01 hasPath、0x02 ready、0x04 sinkOpen、0x08 streamStarted、
    /// 0x10 streamActive、0x20 backoff、0x40 hostNegotiated、0x80 enabled；非法槽或旧 DLL 缺导出返回 0。
    /// </summary>
    public static int GetDs5PcmStatus(int slot)
    {
        if (slot < 0 || slot > 3 || s_pcmUnavailable)
        {
            return 0;
        }

        try
        {
            return (int)DS5PCM_GetStatus(slot);
        }
        catch (EntryPointNotFoundException)
        {
            s_pcmUnavailable = true;
            return 0;
        }
    }

    /// <summary>
    /// 同步停止/join native PCM worker、释放 WASAPI 并清槽/队列（幂等）；仅建议串流窗口 Dispose 或应用退出时调用。
    /// 普通会话结束不要每个会话调用（native 由 SessionStop 处理），停用输出用 <see cref="SetDs5PcmEnabled"/>(false)。
    /// 旧 DLL 缺 DS5PCM_Shutdown 导出时静默降级。
    /// </summary>
    public static void ShutdownDs5Pcm()
    {
        if (s_pcmUnavailable)
        {
            return;
        }

        try
        {
            DS5PCM_Shutdown();
        }
        catch (EntryPointNotFoundException)
        {
            s_pcmUnavailable = true;
        }
    }
}
