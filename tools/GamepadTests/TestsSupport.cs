using MoonlightWinUI;

namespace GamepadTests;

/// <summary>断言用的 Limelight 常量与调用记录检索辅助（src/Streaming/SdlGamepad.cs 中定义同一组位）。</summary>
internal static partial class Tests
{
    // Limelight 按钮位
    private const int FlagA = 0x1000, FlagB = 0x2000, FlagX = 0x4000, FlagY = 0x8000;
    private const int FlagUp = 0x1, FlagDown = 0x2, FlagLeft = 0x4, FlagRight = 0x8;
    private const int FlagPlay = 0x10, FlagBack = 0x20, FlagLsClick = 0x40, FlagRsClick = 0x80;
    private const int FlagLb = 0x100, FlagRb = 0x200, FlagSpecial = 0x400;
    private const int FlagPaddle1 = 0x10000, FlagPaddle2 = 0x20000, FlagPaddle3 = 0x40000, FlagPaddle4 = 0x80000;
    private const int FlagTouchpad = 0x100000, FlagMisc = 0x200000;

    // Limelight 控制器类型 / 能力
    private const int TypeXbox = 0x01, TypePs = 0x02;
    private const int CapAnalogTriggers = 0x01, CapRumble = 0x02, CapTriggerRumble = 0x04, CapTouchpad = 0x08;

    // 26 按钮虚拟手柄：Xbox 不含触摸板键；PS5 额外含 TOUCHPAD(0x100000)
    private const int XboxSupportedButtons = FlagA | FlagB | FlagX | FlagY | FlagUp | FlagDown | FlagLeft | FlagRight
        | FlagPlay | FlagBack | FlagLsClick | FlagRsClick | FlagLb | FlagRb | FlagSpecial
        | FlagPaddle1 | FlagPaddle2 | FlagPaddle3 | FlagPaddle4 | FlagMisc;
    private const int Ps5SupportedButtons = XboxSupportedButtons | FlagTouchpad;
    private const int XboxCaps = CapAnalogTriggers | CapRumble | CapTriggerRumble;
    private const int Ps5Caps = CapAnalogTriggers | CapRumble | CapTriggerRumble | CapTouchpad;

    // 触摸事件 kind
    private const int TouchDown = 1, TouchUp = 2, TouchMove = 3, TouchCancel = 4;

    private static ArrivalRecord[] Arrivals() => GamepadBridge.Arrivals();
    private static SendRecord[] Sends() => GamepadBridge.Sends();
    private static TouchRecord[] Touches() => GamepadBridge.Touches();

    private static SendRecord[] SendsOf(int slot) => GamepadBridge.Sends().Where(s => s.Slot == slot).ToArray();

    private static SendRecord LastSend(int slot)
    {
        var arr = SendsOf(slot);
        Check.True(arr.Length > 0, $"slot {slot} 尚无 Send 调用");
        return arr[^1];
    }

    /// <summary>自 sendIndex 起（按全局 Send 顺序）属于 slot 的记录。</summary>
    private static SendRecord[] SendsSince(int sendIndex, int slot) =>
        GamepadBridge.Sends().Skip(sendIndex).Where(s => s.Slot == slot).ToArray();

    /// <summary>自 arrivalIndex 起的 Arrival 记录（按全局顺序）。</summary>
    private static ArrivalRecord[] ArrivalsSince(int arrivalIndex) => GamepadBridge.Arrivals().Skip(arrivalIndex).ToArray();

    private static TouchRecord[] TouchesSince(int touchIndex, int slot) =>
        GamepadBridge.Touches().Skip(touchIndex).Where(t => t.Slot == slot).ToArray();

    private static ArrivalRecord LastArrival(int slot)
    {
        var arr = GamepadBridge.Arrivals().Where(a => a.Slot == slot).ToArray();
        Check.True(arr.Length > 0, $"slot {slot} 尚无 Arrival");
        return arr[^1];
    }

    private static void CheckNeutral(SendRecord s, int expectedMask, string what)
    {
        Check.Equal(expectedMask, s.Mask, what + " mask");
        Check.Equal(0, s.Buttons, what + " buttons");
        Check.Equal(0, s.Lt, what + " lt");
        Check.Equal(0, s.Rt, what + " rt");
        Check.Equal(0, s.Lx, what + " lx");
        Check.Equal(0, s.Ly, what + " ly");
        Check.Equal(0, s.Rx, what + " rx");
        Check.Equal(0, s.Ry, what + " ry");
    }

    /// <summary>按下（或抬起）一个 SDL 按钮并 Tick 一帧。</summary>
    private static void Tap(Rig rig, VirtualGamepad device, int sdlButton, bool down)
    {
        device.SetButton(sdlButton, down);
        rig.Tick();
    }

    /// <summary>期望的扳机字节：SDL Gamepad 轴 0..32767 → 0..255，四舍五入。</summary>
    private static int ExpectedTriggerByte(int gamepadAxisValue)
    {
        int v = Math.Clamp(gamepadAxisValue, 0, 32767);
        return (int)Math.Round(v * 255.0 / 32767.0, MidpointRounding.AwayFromZero);
    }

    /// <summary>把 SDL 原始扳机轴值注入并返回 SDL Gamepad 映射后的值（0..32767）。</summary>
    private static int InjectTrigger(VirtualGamepad device, int axis, short rawValue)
    {
        device.SetAxis(axis, rawValue);
        return device.ReadGamepadAxis(axis);
    }

    /// <summary>
    /// 生产把“新设备枚举”节流到约 200ms（拔出仍即时检测）；运行中接入虚拟设备后等过该窗口再驱动 Tick。
    /// </summary>
    private static void WaitForHotplugScan() => Thread.Sleep(240);
}
