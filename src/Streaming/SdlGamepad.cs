using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MoonlightWinUI;

internal enum GamepadKind
{
    Unsupported,
    Xbox,
    PlayStation,
}

internal readonly record struct GamepadProbe(
    uint InstanceId, int SdlType, ushort Vendor, ushort Product, string Name, GamepadKind Kind);

internal struct GamepadTouchSample
{
    public bool Down;
    public float X;
    public float Y;
    public float Pressure;
}

/// <summary>
/// SDL3 手柄采集。只初始化手柄子系统（不初始化 SDL 视频，不轮询 SDL 事件队列），
/// 因此不会参与或吞噬 WinUI 窗口的键鼠/指针消息。
/// 一个实例对应一个已打开的 SDL_Gamepad 句柄：句柄在打开时缓存，严禁每个 Tick 重开
/// （SDL_OpenGamepad 会把扳机轴零点改成 -32768，重复打开会改变读数）。
/// 只做设备读取、能力探测、震动与触摸采样，不做跨槽路由。
/// </summary>
internal sealed class SdlGamepad : IDisposable
{
    // ---- Limelight.h 按钮位 ----
    public const int FlagA = 0x1000;
    public const int FlagB = 0x2000;
    public const int FlagX = 0x4000;
    public const int FlagY = 0x8000;
    public const int FlagUp = 0x0001;
    public const int FlagDown = 0x0002;
    public const int FlagLeft = 0x0004;
    public const int FlagRight = 0x0008;
    public const int FlagLb = 0x0100;
    public const int FlagRb = 0x0200;
    public const int FlagPlay = 0x0010;
    public const int FlagBack = 0x0020;
    public const int FlagLsClick = 0x0040;
    public const int FlagRsClick = 0x0080;
    public const int FlagSpecial = 0x0400;
    public const int FlagPaddle1 = 0x010000;
    public const int FlagPaddle2 = 0x020000;
    public const int FlagPaddle3 = 0x040000;
    public const int FlagPaddle4 = 0x080000;
    public const int FlagTouchpad = 0x100000;
    public const int FlagMisc = 0x200000;

    // ---- Limelight.h 控制器能力（LI_CCAP_*，与实例属性 Cap* 区分命名）----
    public const int CapFlagAnalogTriggers = 0x01;
    public const int CapFlagRumble = 0x02;
    public const int CapFlagTriggerRumble = 0x04;
    public const int CapFlagTouchpad = 0x08;
    // 上游 Sunshine gamepad_selection.h：LI_CTYPE_PS(2) 且 caps 带 0x0400 即 DualSense 身份位。
    // 它与 PCM 能力位 0x0200 无关：我们绝不宣称 PCM(0x200)，只在真实 DS5/Edge 上追加此身份位。
    public const int CapFlagDualSenseIdentity = 0x0400;

    // ---- 高级反馈能力位（Limelight.h LI_CCAP_*）：由 Router 按真实能力组合到通告 caps；
    //      本类既有 Caps 字段保持原基础位，不自动追加这些位（兼容既有行为）。
    public const int CapFlagAccel = 0x10;
    public const int CapFlagGyro = 0x20;
    public const int CapFlagBattery = 0x40;
    public const int CapFlagRgbLed = 0x80;

    // ---- SDL3 SDL_SensorType（SDL_sensor.h）----
    private const int SdlSensorAccel = 1;
    private const int SdlSensorGyro = 2;

    // ---- SDL3 SDL_PowerState（SDL_power.h）原值 ----
    public const int PowerStateError = -1;
    public const int PowerStateUnknown = 0;
    public const int PowerStateOnBattery = 1;
    public const int PowerStateNoBattery = 2;
    public const int PowerStateCharging = 3;
    public const int PowerStateCharged = 4;

    // ---- Limelight.h 控制器类型 ----
    public const int ControllerTypeXbox = 0x01;
    public const int ControllerTypePlayStation = 0x02;

    // ---- SDL3 常量 ----
    private const int SdlButtonSouth = 0;
    private const int SdlButtonEast = 1;
    private const int SdlButtonWest = 2;
    private const int SdlButtonNorth = 3;
    private const int SdlButtonBack = 4;
    private const int SdlButtonGuide = 5;
    private const int SdlButtonStart = 6;
    private const int SdlButtonLeftStick = 7;
    private const int SdlButtonRightStick = 8;
    private const int SdlButtonLeftShoulder = 9;
    private const int SdlButtonRightShoulder = 10;
    private const int SdlButtonDpadUp = 11;
    private const int SdlButtonDpadDown = 12;
    private const int SdlButtonDpadLeft = 13;
    private const int SdlButtonDpadRight = 14;
    private const int SdlButtonMisc1 = 15;
    private const int SdlButtonRightPaddle1 = 16;
    private const int SdlButtonLeftPaddle1 = 17;
    private const int SdlButtonRightPaddle2 = 18;
    private const int SdlButtonLeftPaddle2 = 19;
    private const int SdlButtonTouchpad = 20;
    private const int SdlButtonMisc2 = 21;
    private const int SdlButtonMisc6 = 25;

    private const int SdlAxisLeftX = 0;
    private const int SdlAxisLeftY = 1;
    private const int SdlAxisRightX = 2;
    private const int SdlAxisRightY = 3;
    private const int SdlAxisLeftTrigger = 4;
    private const int SdlAxisRightTrigger = 5;

    private const int SdlGamepadTypeXbox360 = 2;
    private const int SdlGamepadTypeXboxOne = 3;
    private const int SdlGamepadTypePs3 = 4;
    private const int SdlGamepadTypePs5 = 6;

    private const string PropCapRumble = "SDL.joystick.cap.rumble";
    private const string PropCapTriggerRumble = "SDL.joystick.cap.trigger_rumble";
    private const string PropCapRgbLed = "SDL.joystick.cap.rgb_led";

    /// <summary>清除扳机效果时使用的 10 字节全零参数（与类型 0x05 配对）。</summary>
    private static readonly byte[] TriggerZeroPayload = new byte[Ds5Effect.TriggerPayloadSize];

    /// <summary>震动持续时间与刷新间隔：持续非零反馈每 500ms 重发一次 1000ms 效果，到期自动衰减为停。</summary>
    public const uint RumbleDurationMs = 1000;
    public const long RumbleRefreshMs = 500;

    private readonly (int Button, int Flag)[] _buttonMap;
    private readonly float[] _sensorBuffer = new float[3];
    private IntPtr _gamepad;
    private IntPtr _joystick;
    private bool _accelEnabled;
    private bool _gyroEnabled;
    private bool _batterySeen;

    public uint InstanceId { get; }
    public GamepadKind Kind { get; }
    public int SdlType { get; }
    public ushort Vendor { get; }
    public ushort Product { get; }
    public string Name { get; }
    public int SupportedButtons { get; }
    public int Caps { get; }
    public bool CapRumble { get; }
    public bool CapTriggerRumble { get; }
    public bool CapAnalogTriggers { get; }
    public bool HasTouch { get; }
    public int TouchFingers { get; }

    /// <summary>
    /// 打开时从 SDL_GetGamepadPath 取得的 UTF-8 设备路径快照（未确认/失败为空串，绝不伪造）。
    /// 与当前打开的 SDL 句柄同寿命，打开期间稳定；Dispose 后保留最后一次快照。TryOpen 失败时调用方拿不到实例。
    /// </summary>
    public string DevicePath { get; }

    /// <summary>真实加速度计能力：SDL_GamepadHasSensor(ACCEL)。</summary>
    public bool CapAccel { get; }

    /// <summary>真实陀螺仪能力：SDL_GamepadHasSensor(GYRO)。</summary>
    public bool CapGyro { get; }

    /// <summary>真实 RGB 灯条能力：SDL 属性 SDL.joystick.cap.rgb_led。</summary>
    public bool CapRgbLed { get; }

    /// <summary>
    /// 真实 DualSense / DualSense Edge 自适应扳机能力：仅 Sony VID 0x054C 且 PID 0x0CE6/0x0DF2，
    /// 并且打开时 SDL_SendGamepadEffect 探测成功（原生驱动支持 PS5 effects）。DS4/Xbox/虚拟设备为 false。
    /// </summary>
    public bool CapAdaptiveTriggers { get; }

    /// <summary>
    /// 可用电量信息：一旦 SDL 报告过可用的电池状态与百分比即保持 true；此前每次查询实时探测。
    /// 注意打开初期 SDL 可能尚未收到电池包，此属性可能暂时为 false。
    /// </summary>
    public bool CapBattery => _batterySeen || TryGetBattery(out _, out _);

    public int LimelightType => Kind == GamepadKind.Xbox ? ControllerTypeXbox : ControllerTypePlayStation;

    /// <summary>
    /// 真实 DualSense / DualSense Edge 硬件识别（按槽自动，与手动模式无关）：
    /// SDL gamepad 类型为 PS5(6)，或 Sony VID 0x054C 且 PID 为 0x0CE6(DS5)/0x0DF2(Edge)。
    /// DS4、未知 PS、Xbox 及其他非该 PID 设备一律 false；身份位绝不由模式伪造。
    /// </summary>
    public bool IsDualSenseHardware => SdlType == SdlGamepadTypePs5
        || (Vendor == 0x054C && (Product == 0x0CE6 || Product == 0x0DF2));

    private SdlGamepad(GamepadProbe probe, GamepadKind kind, IntPtr gamepad, IntPtr joystick)
    {
        _gamepad = gamepad;
        _joystick = joystick;
        InstanceId = probe.InstanceId;
        Kind = kind;

        SdlType = Sdl3.GetGamepadType(gamepad);
        Vendor = Sdl3.GetGamepadVendor(gamepad);
        Product = Sdl3.GetGamepadProduct(gamepad);
        Name = Sdl3.PointerToString(Sdl3.GetGamepadName(gamepad));
        if (Name.Length == 0)
        {
            Name = probe.Name;
        }

        DevicePath = ReadDevicePath(gamepad);
        bool capAccel = false;
        bool capGyro = false;
        try
        {
            capAccel = Sdl3.GamepadHasSensor(gamepad, SdlSensorAccel);
            capGyro = Sdl3.GamepadHasSensor(gamepad, SdlSensorGyro);
        }
        catch
        {
            // 可选能力查询失败按无能力处理，绝不影响手柄本体打开。
            capAccel = false;
            capGyro = false;
        }
        CapAccel = capAccel;
        CapGyro = capGyro;

        uint props = Sdl3.GetGamepadProperties(gamepad);
        CapRumble = Sdl3.GetBooleanProperty(props, PropCapRumble, false);
        CapTriggerRumble = Sdl3.GetBooleanProperty(props, PropCapTriggerRumble, false);
        CapAnalogTriggers = Sdl3.GamepadHasAxis(gamepad, SdlAxisLeftTrigger)
            && Sdl3.GamepadHasAxis(gamepad, SdlAxisRightTrigger);
        bool capRgbLed = false;
        try
        {
            capRgbLed = Sdl3.GetBooleanProperty(props, PropCapRgbLed, false);
        }
        catch
        {
            capRgbLed = false;
        }
        CapRgbLed = capRgbLed;

        int pads = Sdl3.GetNumGamepadTouchpads(gamepad);
        int fingers = pads > 0 ? Sdl3.GetNumGamepadTouchpadFingers(gamepad, 0) : 0;
        TouchFingers = Math.Clamp(fingers, 0, 2);
        HasTouch = pads > 0 && TouchFingers > 0;

        int caps = 0;
        if (CapAnalogTriggers) caps |= CapFlagAnalogTriggers;
        if (CapRumble) caps |= CapFlagRumble;
        if (CapTriggerRumble) caps |= CapFlagTriggerRumble;
        if (HasTouch) caps |= CapFlagTouchpad;
        Caps = caps;
        CapAdaptiveTriggers = ProbeAdaptiveTriggers(gamepad);

        // 只映射设备真实存在（SDL_GamepadHasButton）的按钮，能力位由同一张表推导。
        var map = new List<(int, int)>(20);
        AddButton(map, gamepad, SdlButtonSouth, FlagA);
        AddButton(map, gamepad, SdlButtonEast, FlagB);
        AddButton(map, gamepad, SdlButtonWest, FlagX);
        AddButton(map, gamepad, SdlButtonNorth, FlagY);
        AddButton(map, gamepad, SdlButtonBack, FlagBack);
        AddButton(map, gamepad, SdlButtonGuide, FlagSpecial);
        AddButton(map, gamepad, SdlButtonStart, FlagPlay);
        AddButton(map, gamepad, SdlButtonLeftStick, FlagLsClick);
        AddButton(map, gamepad, SdlButtonRightStick, FlagRsClick);
        AddButton(map, gamepad, SdlButtonLeftShoulder, FlagLb);
        AddButton(map, gamepad, SdlButtonRightShoulder, FlagRb);
        AddButton(map, gamepad, SdlButtonDpadUp, FlagUp);
        AddButton(map, gamepad, SdlButtonDpadDown, FlagDown);
        AddButton(map, gamepad, SdlButtonDpadLeft, FlagLeft);
        AddButton(map, gamepad, SdlButtonDpadRight, FlagRight);
        // MISC1..MISC6（Xbox Share / PS Mic 等）统一归入 Limelight 的 MISC_FLAG。
        // 注意 SDL 的按钮索引不连续：MISC1=15，MISC2..MISC6=21..25，中间 16..20 是背键/触摸板，不能一起映射成 MISC。
        AddButton(map, gamepad, SdlButtonMisc1, FlagMisc);
        for (int b = SdlButtonMisc2; b <= SdlButtonMisc6; b++)
        {
            AddButton(map, gamepad, b, FlagMisc);
        }
        // SDL 的右/左 P1、P2 与 Limelight PADDLE1..4 按位置对应。
        AddButton(map, gamepad, SdlButtonRightPaddle1, FlagPaddle1);
        AddButton(map, gamepad, SdlButtonRightPaddle2, FlagPaddle2);
        AddButton(map, gamepad, SdlButtonLeftPaddle1, FlagPaddle3);
        AddButton(map, gamepad, SdlButtonLeftPaddle2, FlagPaddle4);
        // 触摸板点击键（PS）由 SDL_GamepadHasButton 独立判断，不依赖触摸板手指支持；Xbox 类无此按键语义。
        if (kind == GamepadKind.PlayStation)
        {
            AddButton(map, gamepad, SdlButtonTouchpad, FlagTouchpad);
        }

        _buttonMap = map.ToArray();
        int supported = 0;
        foreach (var entry in _buttonMap)
        {
            supported |= entry.Item2;
        }
        SupportedButtons = supported;
    }

    private static void AddButton(List<(int, int)> map, IntPtr gamepad, int sdlButton, int flag)
    {
        if (Sdl3.GamepadHasButton(gamepad, sdlButton))
        {
            map.Add((sdlButton, flag));
        }
    }

    /// <summary>读取未打开设备的基础信息，用于开关过滤和分类；不改变 SDL 设备状态。</summary>
    public static GamepadProbe Probe(uint instanceId)
    {
        int type = Sdl3.GetGamepadTypeForID(instanceId);
        ushort vendor = Sdl3.GetGamepadVendorForID(instanceId);
        ushort product = Sdl3.GetGamepadProductForID(instanceId);
        string name = Sdl3.PointerToString(Sdl3.GetGamepadNameForID(instanceId));
        return new GamepadProbe(instanceId, type, vendor, product, name, Classify(type, vendor));
    }

    public static GamepadKind Classify(int sdlType, ushort vendor)
    {
        if (sdlType == SdlGamepadTypeXbox360 || sdlType == SdlGamepadTypeXboxOne)
        {
            return GamepadKind.Xbox;
        }
        if (sdlType >= SdlGamepadTypePs3 && sdlType <= SdlGamepadTypePs5)
        {
            return GamepadKind.PlayStation;
        }
        if (vendor == 0x045E)
        {
            return GamepadKind.Xbox;
        }
        if (vendor == 0x054C)
        {
            return GamepadKind.PlayStation;
        }
        return GamepadKind.Unsupported;
    }

    /// <summary>读取 SDL_GetGamepadPath 的 UTF-8 快照；未确认/失败一律空串，不伪造路径。</summary>
    private static string ReadDevicePath(IntPtr gamepad)
    {
        try
        {
            return Sdl3.PointerToString(Sdl3.GetGamepadPath(gamepad));
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 探测 PS5 HIDAPI 是否接受 47 字节效果块。只对真实 Sony DualSense(0x0CE6)/Edge(0x0DF2) 发一个
    /// 全 0 的中立块（所有有效位为 0，不改变手柄状态）；失败/不支持/异常一律 false。
    /// </summary>
    private bool ProbeAdaptiveTriggers(IntPtr gamepad)
    {
        if (Vendor != 0x054C || (Product != 0x0CE6 && Product != 0x0DF2))
        {
            return false;
        }
        try
        {
            byte[] probe = Ds5Effect.CreateTriggerState(0, 0, 0, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty);
            return Sdl3.SendGamepadEffect(gamepad, probe, probe.Length);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>打开并缓存句柄；之后所有读取都复用该句柄。</summary>
    public static bool TryOpen(GamepadProbe probe, out SdlGamepad? gamepad, out string error)
    {
        gamepad = null;
        error = string.Empty;

        IntPtr g = Sdl3.OpenGamepad(probe.InstanceId);
        if (g == IntPtr.Zero)
        {
            error = Sdl3.GetError();
            return false;
        }
        IntPtr j = Sdl3.GetGamepadJoystick(g);
        if (j == IntPtr.Zero)
        {
            error = Sdl3.GetError();
            Sdl3.CloseGamepad(g);
            return false;
        }

        try
        {
            gamepad = new SdlGamepad(probe, probe.Kind, g, j);
            return true;
        }
        catch (Exception ex)
        {
            // 构造途中（能力/触摸查询）异常：必须关闭已打开的 SDL 句柄，避免泄漏与僵尸设备。
            Sdl3.CloseGamepad(g);
            gamepad = null;
            error = ex.Message;
            return false;
        }
    }

    public bool IsConnected => _gamepad != IntPtr.Zero && Sdl3.GamepadConnected(_gamepad);

    /// <summary>
    /// 读取一帧状态。Y：SDL 负值朝上 → 取反饱和成正朝上（Limelight/GamepadBridge 约定）；
    /// 扳机：SDL Gamepad API 0..32767 → 0..255 四舍五入。
    /// </summary>
    public void ReadState(out int buttons, out int lt, out int rt,
        out int lx, out int ly, out int rx, out int ry)
    {
        int flags = 0;
        foreach (var entry in _buttonMap)
        {
            if (Sdl3.GetGamepadButton(_gamepad, entry.Button))
            {
                flags |= entry.Flag;
            }
        }
        buttons = flags;
        lx = Sdl3.GetGamepadAxis(_gamepad, SdlAxisLeftX);
        rx = Sdl3.GetGamepadAxis(_gamepad, SdlAxisRightX);
        ly = InvertY(Sdl3.GetGamepadAxis(_gamepad, SdlAxisLeftY));
        ry = InvertY(Sdl3.GetGamepadAxis(_gamepad, SdlAxisRightY));
        lt = TriggerToByte(Sdl3.GetGamepadAxis(_gamepad, SdlAxisLeftTrigger));
        rt = TriggerToByte(Sdl3.GetGamepadAxis(_gamepad, SdlAxisRightTrigger));
    }

    /// <summary>SDL Y 的负值是上推；输出约定正值为上推，-32768 取反后饱和为 32767。</summary>
    internal static int InvertY(int raw)
    {
        return Math.Clamp(-raw, short.MinValue, short.MaxValue);
    }

    /// <summary>SDL Gamepad API 扳机轴 0..32767 → 0..255，满量程 255，四舍五入。</summary>
    internal static int TriggerToByte(int raw)
    {
        int v = Math.Clamp(raw, 0, 32767);
        return (v * 255 + 16384) / 32767;
    }

    public bool TryReadTouch(int finger, out GamepadTouchSample sample)
    {
        sample = default;
        if (finger < 0 || finger >= TouchFingers)
        {
            return false;
        }
        if (!Sdl3.GetGamepadTouchpadFinger(_gamepad, 0, finger,
                out byte down, out float x, out float y, out float pressure))
        {
            return false;
        }
        sample = new GamepadTouchSample
        {
            Down = down != 0,
            X = float.IsFinite(x) ? Math.Clamp(x, 0f, 1f) : 0f,
            Y = float.IsFinite(y) ? Math.Clamp(y, 0f, 1f) : 0f,
            Pressure = float.IsFinite(pressure) ? Math.Clamp(pressure, 0f, 1f) : 0f,
        };
        return true;
    }

    /// <summary>
    /// 双马达（串流路由用）。仅当 SDL 报告真实能力（cap.rumble）时才下发；无能力直接返回 true（视为无需下发）。
    /// durationMs 默认 1000ms，路由每 500ms 续期；到期由 SDL 自动停震。
    /// </summary>
    public bool Rumble(ushort low, ushort high, uint durationMs = RumbleDurationMs)
    {
        if (!CapRumble || _joystick == IntPtr.Zero)
        {
            return CapRumble ? false : true;
        }
        return Sdl3.RumbleJoystick(_joystick, low, high, durationMs);
    }

    /// <summary>
    /// 仅诊断/应用内自测用：不看能力位，直接调用 SDL_RumbleJoystick 真实下发双马达非零值并返回 SDL 是否接受。
    /// 串流路由不得使用（不伪造能力）；用于确认“能力位缺失时 SDL 实际能否下发”以及取得 SDL_GetError。
    /// </summary>
    public bool RumbleDirect(ushort low, ushort high, uint durationMs)
    {
        if (_joystick == IntPtr.Zero)
        {
            return false;
        }
        return Sdl3.RumbleJoystick(_joystick, low, high, durationMs);
    }

    /// <summary>
    /// 普通扳机马达（Xbox Elite 等真实支持者）。DS5 的 SDL PS5 驱动此通道恒返回 Unsupported，
    /// 绝不把普通扳机震动/CapTriggerRumble 当作自适应扳机；DS5 自适应阻力只走 SetAdaptiveTriggers。
    /// </summary>
    public bool RumbleTriggers(ushort left, ushort right)
    {
        if (!CapTriggerRumble || _joystick == IntPtr.Zero)
        {
            return CapTriggerRumble ? false : true;
        }
        return Sdl3.RumbleJoystickTriggers(_joystick, left, right, RumbleDurationMs);
    }

    /// <summary>
    /// 立即清空马达；0 强度调用按 SDL 约定立刻停止震动。
    /// 路由/正常路径按真实能力停震；<paramref name="force"/> 仅自测兜底使用：即使未声明双马达能力也直接下发主马达 0（扳机仍仅真实能力才调用）。
    /// </summary>
    public void StopRumble(bool force = false)
    {
        if (_joystick == IntPtr.Zero)
        {
            return;
        }
        if (force || CapRumble)
        {
            Sdl3.RumbleJoystick(_joystick, 0, 0, 0);
        }
        if (CapTriggerRumble)
        {
            Sdl3.RumbleJoystickTriggers(_joystick, 0, 0, 0);
        }
    }

    // ================= 高级反馈：传感器 / LED / 电量 / 自适应扳机 =================

    /// <summary>
    /// 设置加速度计/陀螺仪上报开关（初始均关闭）。只对本设备真实存在（CapAccel/CapGyro）的传感器
    /// 调用 SDL_SetGamepadSensorEnabled；不支持却被要求开启则失败。两个请求都会尝试，全部成功返回 true。
    /// 原生失败返回 false，错误可用 Sdl3.GetError() 读取。未成功启用的传感器不会被读取。
    /// </summary>
    public bool SetSensorEnabled(bool accel, bool gyro)
    {
        if (_gamepad == IntPtr.Zero)
        {
            return false;
        }

        bool ok = true;
        if (CapAccel)
        {
            if (accel != _accelEnabled)
            {
                bool changed = false;
                try
                {
                    changed = Sdl3.SetGamepadSensorEnabled(_gamepad, SdlSensorAccel, accel);
                }
                catch
                {
                    changed = false;
                }
                if (changed) _accelEnabled = accel;
                else ok = false;
            }
        }
        else if (accel)
        {
            ok = false;
        }

        if (CapGyro)
        {
            if (gyro != _gyroEnabled)
            {
                bool changed = false;
                try
                {
                    changed = Sdl3.SetGamepadSensorEnabled(_gamepad, SdlSensorGyro, gyro);
                }
                catch
                {
                    changed = false;
                }
                if (changed) _gyroEnabled = gyro;
                else ok = false;
            }
        }
        else if (gyro)
        {
            ok = false;
        }
        return ok;
    }

    /// <summary>读取加速度计（m/s²，含重力；SDL 轴约定：+X 右、+Y 上、+Z 朝用户）。</summary>
    /// <remarks>只有成功启用过加速度计才读取 SDL；否则不轮询，输出 0 并返回 false。非有限值按失败处理。</remarks>
    public bool ReadAccel(out float x, out float y, out float z)
    {
        x = y = z = 0f;
        return ReadSensor(SdlSensorAccel, CapAccel && _accelEnabled, ref x, ref y, ref z);
    }

    /// <summary>读取陀螺仪（原始 SDL 单位：弧度/秒 rad/s；需要 deg/s 的调用方自行乘 180/π）。</summary>
    /// <remarks>只有成功启用过陀螺仪才读取 SDL；否则不轮询，输出 0 并返回 false。非有限值按失败处理。</remarks>
    public bool ReadGyro(out float x, out float y, out float z)
    {
        x = y = z = 0f;
        return ReadSensor(SdlSensorGyro, CapGyro && _gyroEnabled, ref x, ref y, ref z);
    }

    private bool ReadSensor(int sdlSensorType, bool enabled, ref float x, ref float y, ref float z)
    {
        if (!enabled || _gamepad == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            if (!IsConnected)
            {
                return false;
            }
            float[] buffer = _sensorBuffer;
            if (!Sdl3.GetGamepadSensorData(_gamepad, sdlSensorType, buffer, 3))
            {
                return false;
            }
            if (!float.IsFinite(buffer[0]) || !float.IsFinite(buffer[1]) || !float.IsFinite(buffer[2]))
            {
                return false;
            }
            x = buffer[0];
            y = buffer[1];
            z = buffer[2];
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 设置手柄 RGB 灯条（SDL_SetGamepadLED 原生调用）。仅当真实能力 CapRgbLed 且已连接时调用；
    /// 非支持设备或 SDL 拒绝返回 false（原生失败错误在 Sdl3.GetError()）。
    /// 只走 SDL 的灯光有效位，不改动扳机阻力或普通马达；持续灯光由手柄保存状态。
    /// </summary>
    public bool SetLed(byte r, byte g, byte b)
    {
        if (!CapRgbLed || _gamepad == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            if (!IsConnected)
            {
                return false;
            }
            return Sdl3.SetGamepadLED(_gamepad, r, g, b);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 读取可用电量。sdlPowerState 为 SDL_PowerState 原值（-1 ERROR,0 UNKNOWN,1 ON_BATTERY,
    /// 2 NO_BATTERY,3 CHARGING,4 CHARGED），sdlPercent 为 SDL 原始百分比（未知为 -1）。
    /// 仅当状态为 ON_BATTERY/CHARGING/CHARGED 且百分比在 0..100 时返回 true；否则 false（仍尽量输出原值）。
    /// 成功一次后 CapBattery 保持 true。
    /// </summary>
    public bool TryGetBattery(out int sdlPowerState, out int sdlPercent)
    {
        sdlPowerState = PowerStateUnknown;
        sdlPercent = -1;
        if (_gamepad == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            if (!IsConnected)
            {
                return false;
            }
            int state = Sdl3.GetGamepadPowerInfo(_gamepad, out int percent);
            sdlPowerState = state;
            sdlPercent = percent;
            bool usable = (state == PowerStateOnBattery || state == PowerStateCharging || state == PowerStateCharged)
                && percent >= 0 && percent <= 100;
            if (usable)
            {
                _batterySeen = true;
            }
            return usable;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 下发 DS5/Edge 自适应扳机整包（Moonlight 协议字段：eventFlags 0x04=右、0x08=左为本次变化侧；
    /// typeLeft+left[10] 写 offset 21..31，typeRight+right[10] 写 offset 10..20）。
    /// 仅真实 Sony DualSense/Edge 且 CapAdaptiveTriggers 时可发送 47 字节 DS5EffectsState_t；
    /// SDL3 驱动负责 USB/BT 封装。只置触发有效位，不置震动/LED 位，故不覆盖 SDL 管理的震动/灯光。
    /// 被选侧 type==0 规范化为 OFF(0x05)+全 0 参数（兼容“types=0 清阻力”调用约定）；其余类型/参数原样透传。
    /// 非支持设备/参数不足/未连接/SDL 拒绝/异常返回 false；事件不含触发位时为 true 空操作。
    /// </summary>
    public bool SetAdaptiveTriggers(byte eventFlags, byte typeLeft, byte typeRight, byte[] left, byte[] right)
    {
        if (!CapAdaptiveTriggers || _gamepad == IntPtr.Zero)
        {
            return false;
        }
        byte enabled = (byte)(eventFlags & Ds5Effect.TriggerEnableMask);
        if (enabled == 0)
        {
            return true;
        }

        ReadOnlySpan<byte> leftSpan = left;
        ReadOnlySpan<byte> rightSpan = right;
        if ((enabled & Ds5Effect.EnableLeftTrigger) != 0)
        {
            if (typeLeft == 0)
            {
                typeLeft = Ds5Effect.ClearTriggerType;
                leftSpan = TriggerZeroPayload;
            }
            else if (left is null || left.Length < Ds5Effect.TriggerPayloadSize)
            {
                return false;
            }
        }
        if ((enabled & Ds5Effect.EnableRightTrigger) != 0)
        {
            if (typeRight == 0)
            {
                typeRight = Ds5Effect.ClearTriggerType;
                rightSpan = TriggerZeroPayload;
            }
            else if (right is null || right.Length < Ds5Effect.TriggerPayloadSize)
            {
                return false;
            }
        }

        try
        {
            if (!IsConnected)
            {
                return false;
            }
            byte[] state = Ds5Effect.CreateTriggerState(enabled, typeLeft, typeRight, leftSpan, rightSpan);
            return Sdl3.SendGamepadEffect(_gamepad, state, state.Length);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 关闭两侧自适应阻力（OFF=0x05 + 10 个 0，有效位 0x0C）。只在 CapAdaptiveTriggers 时尝试；
    /// 任何失败/异常都吞掉，适合失焦、流结束、热拔出与 Dispose 清理路径。非支持设备不做任何事。
    /// </summary>
    public void ClearAdaptiveTriggers()
    {
        if (!CapAdaptiveTriggers || _gamepad == IntPtr.Zero)
        {
            return;
        }
        try
        {
            byte[] clear = Ds5Effect.CreateClearState();
            Sdl3.SendGamepadEffect(_gamepad, clear, clear.Length);
        }
        catch
        {
            // 清理路径尽力而为。
        }
    }

    public void Dispose()
    {
        if (_gamepad != IntPtr.Zero)
        {
            // 先停传感器上报，再尽量清除自适应阻力，最后才关闭句柄；清理失败不阻止释放。
            try
            {
                if (_accelEnabled)
                {
                    try { Sdl3.SetGamepadSensorEnabled(_gamepad, SdlSensorAccel, false); } catch { }
                }
                if (_gyroEnabled)
                {
                    try { Sdl3.SetGamepadSensorEnabled(_gamepad, SdlSensorGyro, false); } catch { }
                }
                _accelEnabled = false;
                _gyroEnabled = false;
                ClearAdaptiveTriggers();
                Sdl3.CloseGamepad(_gamepad);
            }
            finally
            {
                _accelEnabled = false;
                _gyroEnabled = false;
                _gamepad = IntPtr.Zero;
                _joystick = IntPtr.Zero;
            }
        }
    }
}

/// <summary>SDL3 的薄 P/Invoke 层。所有返回/参数 bool 显式封送为 1 字节（SDL_bool / C bool）。</summary>
internal static class Sdl3
{
    private const string Dll = "SDL3.dll";
    private const System.Runtime.InteropServices.CallingConvention CC = CallingConvention.Cdecl;

    public const int SdlInitGamepad = 0x00002000;
    private const int SdlHintOverride = 2;

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_InitSubSystem(uint flags);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern void SDL_QuitSubSystem(uint flags);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true, EntryPoint = "SDL_GetError")]
    private static extern IntPtr SDL_GetErrorRaw();

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_SetHintWithPriority(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int priority);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern void SDL_PumpEvents();

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern void SDL_UpdateGamepads();

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern void SDL_FlushEvents(uint minType, uint maxType);

    // SDL 手柄事件区间（SDL_events.h）：只清手柄事件，绝不全局 FlushEvents（不碰其它子系统事件）。
    private const uint SdlEventJoystickFirst = 0x600; // SDL_EVENT_JOYSTICK_AXIS_MOTION
    private const uint SdlEventJoystickLast = 0x608;  // SDL_EVENT_JOYSTICK_UPDATE_COMPLETE
    private const uint SdlEventGamepadFirst = 0x650;  // SDL_EVENT_GAMEPAD_AXIS_MOTION
    private const uint SdlEventGamepadLast = 0x65D;   // SDL_EVENT_GAMEPAD_CAPSENSE_RELEASE

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern void SDL_SetJoystickEventsEnabled([MarshalAs(UnmanagedType.U1)] bool enabled);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern IntPtr SDL_GetGamepads(out int count);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern void SDL_free(IntPtr mem);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern IntPtr SDL_OpenGamepad(uint instanceId);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern void SDL_CloseGamepad(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern IntPtr SDL_GetGamepadJoystick(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern int SDL_GetGamepadType(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern ushort SDL_GetGamepadVendor(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern ushort SDL_GetGamepadProduct(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern IntPtr SDL_GetGamepadName(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern int SDL_GetGamepadTypeForID(uint instanceId);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern ushort SDL_GetGamepadVendorForID(uint instanceId);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern ushort SDL_GetGamepadProductForID(uint instanceId);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern IntPtr SDL_GetGamepadNameForID(uint instanceId);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern uint SDL_GetGamepadProperties(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GetBooleanProperty(uint props,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.U1)] bool defaultValue);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GamepadHasButton(IntPtr gamepad, int button);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GamepadHasAxis(IntPtr gamepad, int axis);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GetGamepadButton(IntPtr gamepad, int button);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern short SDL_GetGamepadAxis(IntPtr gamepad, int axis);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GamepadConnected(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern int SDL_GetNumGamepadTouchpads(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern int SDL_GetNumGamepadTouchpadFingers(IntPtr gamepad, int touchpad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GetGamepadTouchpadFinger(IntPtr gamepad, int touchpad, int finger,
        out byte down, out float x, out float y, out float pressure);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_RumbleJoystick(IntPtr joystick, ushort low, ushort high, uint durationMs);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_RumbleJoystickTriggers(IntPtr joystick, ushort left, ushort right, uint durationMs);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern IntPtr SDL_GetGamepadPath(IntPtr gamepad);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_SendGamepadEffect(IntPtr gamepad, byte[] data, int size);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_SetGamepadLED(IntPtr gamepad, byte red, byte green, byte blue);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GamepadHasSensor(IntPtr gamepad, int type);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_SetGamepadSensorEnabled(IntPtr gamepad, int type,
        [MarshalAs(UnmanagedType.U1)] bool enabled);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GamepadSensorEnabled(IntPtr gamepad, int type);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SDL_GetGamepadSensorData(IntPtr gamepad, int type,
        [Out] float[] data, int numValues);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern float SDL_GetGamepadSensorDataRate(IntPtr gamepad, int type);

    [DllImport(Dll, CallingConvention = CC, ExactSpelling = true)]
    private static extern int SDL_GetGamepadPowerInfo(IntPtr gamepad, out int percent);

    public static string GetError()
    {
        try
        {
            return Marshal.PtrToStringUTF8(SDL_GetErrorRaw()) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string PointerToString(IntPtr p)
    {
        return p == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUTF8(p) ?? string.Empty);
    }

    /// <summary>
    /// 初始化 SDL 手柄子系统并设置 hints（必须在 SDL_InitSubSystem 之前）。
    /// 只初始化 GAMEPAD/JOYSTICK/EVENTS，不启动 SDL 视频/音频。
    /// </summary>
    public static bool Initialize(out string error)
    {
        error = string.Empty;
        try
        {
            // 蓝牙 DualSense 需要增强报告才能拿到触控板/扩展按键（默认即开，这里显式保证）。
            SDL_SetHintWithPriority("SDL_JOYSTICK_ENHANCED_REPORTS", "1", SdlHintOverride);
            // 本进程没有 SDL 窗口（WinUI 提供窗口）；允许 SDL 在无焦点时继续刷新设备/热插拔，焦点中立由 Tick(focused) 强制执行。
            SDL_SetHintWithPriority("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1", SdlHintOverride);
            // 其余驱动提示（RAWINPUT_CORRELATE_XINPUT / HIDAPI_PS5 等）保持 SDL 默认或用户/测试配置，不覆盖：
            // 关闭 RAWINPUT→XInput 关联会丢失真实 Xbox 的扳机/震动数据。

            if (!SDL_InitSubSystem(SdlInitGamepad))
            {
                error = GetError();
                return false;
            }
            // 不投递手柄轴/按键事件（我们直接读状态），再配合每 Tick 清空队列，SDL 事件队列不会无界增长。
            SDL_SetJoystickEventsEnabled(false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>只退出本实例调用的那一次 SDL_InitSubSystem（引用计数平衡），不跨线程/跨上下文假设；不恢复全局事件开关（避免影响同进程其它已持有的 SDL 手柄会话）。</summary>
    public static void Shutdown()
    {
        try
        {
            SDL_QuitSubSystem(SdlInitGamepad);
        }
        catch
        {
            // 退出路径忽略
        }
    }

    /// <summary>
    /// 每拍调用（廉价，无分配）：SDL 要求不使用 SDL 事件循环时必须手动 Pump/Update 才能刷新轴/按钮/触摸、
    /// 热插拔状态与震动计时。随后只清空 SDL 的 joystick/gamepad 事件区间，防止事件队列无界增长；
    /// 不 Poll、不触碰窗口消息、不影响其它子系统事件。
    /// </summary>
    public static void PumpAndUpdate()
    {
        SDL_PumpEvents();
        SDL_UpdateGamepads();
        SDL_FlushEvents(SdlEventJoystickFirst, SdlEventJoystickLast);
        SDL_FlushEvents(SdlEventGamepadFirst, SdlEventGamepadLast);
    }

    /// <summary>枚举当前 SDL gamepad 实例 ID（调用方按 ~200ms 或 Prepare 时调用，避免每个 UI Tick 分配数组）。须 return 的数组由 SDL_free 释放。</summary>
    public static void Enumerate(out uint[] ids)
    {
        IntPtr arr = SDL_GetGamepads(out int count);
        if (arr == IntPtr.Zero || count <= 0)
        {
            if (arr != IntPtr.Zero)
            {
                SDL_free(arr);
            }
            ids = Array.Empty<uint>();
            return;
        }
        try
        {
            ids = new uint[count];
            for (int i = 0; i < count; i++)
            {
                ids[i] = unchecked((uint)Marshal.ReadInt32(arr, i * sizeof(uint)));
            }
        }
        finally
        {
            SDL_free(arr);
        }
    }

    public static int GetGamepadTypeForID(uint id) => SDL_GetGamepadTypeForID(id);
    public static ushort GetGamepadVendorForID(uint id) => SDL_GetGamepadVendorForID(id);
    public static ushort GetGamepadProductForID(uint id) => SDL_GetGamepadProductForID(id);
    public static IntPtr GetGamepadNameForID(uint id) => SDL_GetGamepadNameForID(id);
    public static IntPtr OpenGamepad(uint id) => SDL_OpenGamepad(id);
    public static void CloseGamepad(IntPtr g) => SDL_CloseGamepad(g);
    public static IntPtr GetGamepadJoystick(IntPtr g) => SDL_GetGamepadJoystick(g);
    public static int GetGamepadType(IntPtr g) => SDL_GetGamepadType(g);
    public static ushort GetGamepadVendor(IntPtr g) => SDL_GetGamepadVendor(g);
    public static ushort GetGamepadProduct(IntPtr g) => SDL_GetGamepadProduct(g);
    public static IntPtr GetGamepadName(IntPtr g) => SDL_GetGamepadName(g);
    public static uint GetGamepadProperties(IntPtr g) => SDL_GetGamepadProperties(g);
    public static bool GetBooleanProperty(uint props, string name, bool defaultValue) => SDL_GetBooleanProperty(props, name, defaultValue);
    public static bool GamepadHasButton(IntPtr g, int button) => SDL_GamepadHasButton(g, button);
    public static bool GamepadHasAxis(IntPtr g, int axis) => SDL_GamepadHasAxis(g, axis);
    public static bool GetGamepadButton(IntPtr g, int button) => SDL_GetGamepadButton(g, button);
    public static short GetGamepadAxis(IntPtr g, int axis) => SDL_GetGamepadAxis(g, axis);
    public static bool GamepadConnected(IntPtr g) => SDL_GamepadConnected(g);
    public static int GetNumGamepadTouchpads(IntPtr g) => SDL_GetNumGamepadTouchpads(g);
    public static int GetNumGamepadTouchpadFingers(IntPtr g, int touchpad) => SDL_GetNumGamepadTouchpadFingers(g, touchpad);
    public static bool GetGamepadTouchpadFinger(IntPtr g, int touchpad, int finger,
        out byte down, out float x, out float y, out float pressure)
        => SDL_GetGamepadTouchpadFinger(g, touchpad, finger, out down, out x, out y, out pressure);
    public static bool RumbleJoystick(IntPtr j, ushort low, ushort high, uint durationMs) => SDL_RumbleJoystick(j, low, high, durationMs);
    public static bool RumbleJoystickTriggers(IntPtr j, ushort left, ushort right, uint durationMs) => SDL_RumbleJoystickTriggers(j, left, right, durationMs);
    public static IntPtr GetGamepadPath(IntPtr g) => SDL_GetGamepadPath(g);
    public static bool SendGamepadEffect(IntPtr g, byte[] data, int size) => SDL_SendGamepadEffect(g, data, size);
    public static bool SetGamepadLED(IntPtr g, byte r, byte green, byte blue) => SDL_SetGamepadLED(g, r, green, blue);
    public static bool GamepadHasSensor(IntPtr g, int type) => SDL_GamepadHasSensor(g, type);
    public static bool SetGamepadSensorEnabled(IntPtr g, int type, bool enabled) => SDL_SetGamepadSensorEnabled(g, type, enabled);
    public static bool GamepadSensorEnabled(IntPtr g, int type) => SDL_GamepadSensorEnabled(g, type);
    public static bool GetGamepadSensorData(IntPtr g, int type, float[] data, int numValues)
        => SDL_GetGamepadSensorData(g, type, data, numValues);
    public static float GetGamepadSensorDataRate(IntPtr g, int type) => SDL_GetGamepadSensorDataRate(g, type);
    public static int GetGamepadPowerInfo(IntPtr g, out int percent) => SDL_GetGamepadPowerInfo(g, out percent);
}
