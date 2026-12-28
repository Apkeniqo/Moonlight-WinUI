namespace MoonlightWinUI;

/// <summary>
/// 上报给主机的虚拟手柄类型/身份模式（GamepadInput 构造时固定，整场串流会话不变；新建实例下次串流生效）。
/// 与上游 Sunshine gamepad_selection.h 对应：type=2 且 caps 含 0x0400 表示 DualSense 身份（不是 PCM 0x0200）。
/// </summary>
public enum GamepadMode
{
    /// <summary>自动：Xbox 实体设备报 Xbox 类型；PS 实体设备报 PS 类型；仅真实 DualSense/Edge 追加 0x0400 身份位。</summary>
    Auto = 0,

    /// <summary>手动 Xbox 360：全部支持设备报 Xbox 类型（1），去掉触摸板能力/点击/触摸发送。</summary>
    Xbox360 = 1,

    /// <summary>手动 DualShock 4：全部支持设备报 PS 类型（2），不加 DualSense 身份位；能力/触摸/震动保持真实。</summary>
    DualShock4 = 2,

    /// <summary>手动 DualSense：全部支持设备报 PS 类型（2）；只有真实 DualSense/Edge 追加 0x0400 身份位（会话层用 gamepad=ds5 强制），不伪造能力。</summary>
    DualSense = 3,
}
