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
///     本类不吞异常（尤其 SetLaunchMask 必须让调用方看出旧 DLL 缺导出）。
/// </summary>
internal static class GamepadBridge
{
    private const string NativeDll = "mlrender.dll";

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MS_GamepadSetLaunchMask(int mask);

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

    /// <summary>MLC 输入流就绪且未进入停止/断开时为 true；为 false 时 Send/Arrival/Touch 返回 -1。</summary>
    public static bool IsConnected => MS_GamepadIsConnected() != 0;

    /// <summary>
    /// 上报启动前（StartStream 之前）的活动手柄位图，原生在 MS_Start 内快照，
    /// /launch 与 /resume 的 remoteControllersBitmap 和 gcmap 都用这份快照。低 4 位有效。
    /// </summary>
    public static void SetLaunchMask(int mask)
    {
        MS_GamepadSetLaunchMask(mask & 0x0F);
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
}
