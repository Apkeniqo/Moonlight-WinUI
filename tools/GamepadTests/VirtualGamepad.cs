using System.Runtime.InteropServices;

namespace GamepadTests;

/// <summary>
/// 一个通过 SDL_AttachVirtualJoystick 附加到 SDL 的虚拟 Xbox 风格手柄。
/// 测试通过它注入按钮/轴/触摸，并通过 SDL 的 Rumble / RumbleTriggers 回调
/// 捕获生产代码真正写回设备的震动值（不接触任何真实设备）。
/// </summary>
public sealed unsafe class VirtualGamepad : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte RumbleFn(IntPtr userdata, ushort low, ushort high);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte RumbleTriggersFn(IntPtr userdata, ushort left, ushort right);

    // 委托必须是静态且被引用，防止 GC 回收后被 SDL 回调到野指针。
    private static readonly RumbleFn s_rumble = OnRumble;
    private static readonly RumbleTriggersFn s_rumbleTriggers = OnRumbleTriggers;

    private IntPtr _joystick;
    private IntPtr _nameMem;
    private IntPtr _touchpadsMem;
    private GCHandle _self;
    private bool _disposed;

    private readonly object _gate = new();
    private int _rumbleCount;
    private int _triggerCount;
    private ushort _lastLow, _lastHigh, _lastLeft, _lastRight;
    private readonly List<(ushort Low, ushort High)> _rumbleHistory = new();
    private readonly List<(ushort Left, ushort Right)> _triggerHistory = new();
    private readonly List<(ushort Low, ushort High)> _rawRumble = new();

    public uint InstanceId { get; private set; }
    public string Name { get; }
    public ushort VendorId { get; }
    public ushort ProductId { get; }
    public int NumFingers { get; }
    public int NumButtons { get; }
    public int NumAxes { get; }
    public bool Detached { get; private set; }

    /// <summary>底层 SDL_Joystick*；只用于读取状态与 Rumble 触发，测试自己打开。</summary>
    public IntPtr JoystickHandle => _joystick;

    private VirtualGamepad(string name, ushort vendorId, ushort productId, int nfingers, int nbuttons, int naxes, uint instanceId, IntPtr handle)
    {
        Name = name;
        VendorId = vendorId;
        ProductId = productId;
        NumFingers = nfingers;
        NumButtons = nbuttons;
        NumAxes = naxes;
        InstanceId = instanceId;
        _joystick = handle;
    }

    /// <summary>
    /// 附加一个虚拟手柄。Xbox 用 vendor 0x045e / product 0x0b12；
    /// PS5 DualSense 用 vendor 0x054c / product 0x0ce6（真实 USB id）。
    /// type 一律 SDL_JOYSTICK_TYPE_GAMEPAD，轴 6 个、按钮 26 个（含触摸板键），
    /// 轴/按钮都标记为有效位图，触摸板 1 个（nfingers 默认 2）。
    /// </summary>
    public static VirtualGamepad Attach(string name, ushort vendorId, ushort productId, int nfingers = 2)
    {
        const int nbuttons = Sdl.BTN_COUNT;
        const int naxes = Sdl.AXIS_COUNT;

        var device = new VirtualGamepad(name, vendorId, productId, nfingers, nbuttons, naxes, 0, IntPtr.Zero);
        device._nameMem = Marshal.StringToCoTaskMemUTF8(name);
        if (nfingers > 0)
        {
            var tp = new Sdl.TouchpadDesc { nfingers = (ushort)nfingers };
            device._touchpadsMem = Marshal.AllocHGlobal(Marshal.SizeOf<Sdl.TouchpadDesc>());
            Marshal.StructureToPtr(tp, device._touchpadsMem, false);
        }

        device._self = GCHandle.Alloc(device, GCHandleType.Normal);

        var desc = new Sdl.VirtualJoystickDesc
        {
            version = (uint)sizeof(Sdl.VirtualJoystickDesc),
            type = Sdl.JOYSTICK_TYPE_GAMEPAD,
            vendor_id = vendorId,
            product_id = productId,
            naxes = naxes,
            nbuttons = nbuttons,
            nballs = 0,
            nhats = 0,
            ntouchpads = (ushort)(nfingers > 0 ? 1 : 0),
            nsensors = 0,
            button_mask = nbuttons >= 32 ? uint.MaxValue : (1u << nbuttons) - 1,
            axis_mask = naxes >= 32 ? uint.MaxValue : (1u << naxes) - 1,
            name = device._nameMem,
            touchpads = device._touchpadsMem,
            userdata = GCHandle.ToIntPtr(device._self),
            Rumble = Marshal.GetFunctionPointerForDelegate(s_rumble),
            RumbleTriggers = Marshal.GetFunctionPointerForDelegate(s_rumbleTriggers),
        };

        uint id = Sdl.SDL_AttachVirtualJoystick(&desc);
        if (id == 0)
        {
            string err = Sdl.Error();
            device.ReleaseNativeResources();
            throw new InvalidOperationException($"SDL_AttachVirtualJoystick 失败: {err}");
        }

        device.InstanceId = id;
        device._joystick = Sdl.SDL_OpenJoystick(id);
        if (device._joystick == IntPtr.Zero)
        {
            string err = Sdl.Error();
            Sdl.SDL_DetachVirtualJoystick(id);
            device.ReleaseNativeResources();
            throw new InvalidOperationException($"SDL_OpenJoystick 失败: {err}");
        }

        return device;
    }

    private static byte OnRumble(IntPtr userdata, ushort low, ushort high)
    {
        try
        {
            if (userdata != IntPtr.Zero && GCHandle.FromIntPtr(userdata).Target is VirtualGamepad dev)
            {
                dev.RecordRumble(low, high);
            }
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private static byte OnRumbleTriggers(IntPtr userdata, ushort left, ushort right)
    {
        try
        {
            if (userdata != IntPtr.Zero && GCHandle.FromIntPtr(userdata).Target is VirtualGamepad dev)
            {
                dev.RecordTriggers(left, right);
            }
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private void RecordRumble(ushort low, ushort high)
    {
        lock (_gate)
        {
            _rawRumble.Add((low, high));
            _rumbleCount++;
            _lastLow = low;
            _lastHigh = high;
            _rumbleHistory.Add((low, high));
        }
    }

    private void RecordTriggers(ushort left, ushort right)
    {
        lock (_gate)
        {
            _triggerCount++;
            _lastLeft = left;
            _lastRight = right;
            _triggerHistory.Add((left, right));
        }
    }

    /// <summary>最近一次 Rumble 回调的 (low, high)；从未收到则 (0,0)。</summary>
    public (ushort Low, ushort High) LastRumble
    {
        get { lock (_gate) return (_lastLow, _lastHigh); }
    }

    /// <summary>最近一次 RumbleTriggers 回调的 (left, right)；从未收到则 (0,0)。</summary>
    public (ushort Left, ushort Right) LastTriggerRumble
    {
        get { lock (_gate) return (_lastLeft, _lastRight); }
    }

    public int RumbleCount { get { lock (_gate) return _rumbleCount; } }
    public int TriggerRumbleCount { get { lock (_gate) return _triggerCount; } }

    public (ushort Low, ushort High)[] RumbleHistory { get { lock (_gate) return _rumbleHistory.ToArray(); } }
    public (ushort Left, ushort Right)[] TriggerRumbleHistory { get { lock (_gate) return _triggerHistory.ToArray(); } }

    /// <summary>清零测试端记录的震动历史（不影响 SDL 中设备的震动状态）。</summary>
    public void ResetRumbleLog()
    {
        lock (_gate)
        {
            _rumbleCount = 0;
            _triggerCount = 0;
            _lastLow = _lastHigh = _lastLeft = _lastRight = 0;
            _rumbleHistory.Clear();
            _triggerHistory.Clear();
            _rawRumble.Clear();
        }
    }

    // ---------------- 输入注入 ----------------

    private void EnsureAlive()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(VirtualGamepad));
    }

    public void SetButton(int gamepadButton, bool down)
    {
        EnsureAlive();
        if (Sdl.SDL_SetJoystickVirtualButton(_joystick, gamepadButton, (byte)(down ? 1 : 0)) == 0)
            throw new InvalidOperationException($"SDL_SetJoystickVirtualButton({gamepadButton}) 失败: {Sdl.Error()}");
        Sdl.SDL_UpdateJoysticks();
    }

    public void SetAxis(int gamepadAxis, short value)
    {
        EnsureAlive();
        if (Sdl.SDL_SetJoystickVirtualAxis(_joystick, gamepadAxis, value) == 0)
            throw new InvalidOperationException($"SDL_SetJoystickVirtualAxis({gamepadAxis}) 失败: {Sdl.Error()}");
        Sdl.SDL_UpdateJoysticks();
    }

    /// <summary>触摸板注入。x/y 归一化 0..1，pressure 0..1；down=true 表示手指按下/移动。</summary>
    public void SetTouchpad(int finger, bool down, float x, float y, float pressure)
    {
        EnsureAlive();
        if (NumFingers <= 0) throw new InvalidOperationException("该虚拟设备没有触摸板");
        if (Sdl.SDL_SetJoystickVirtualTouchpad(_joystick, 0, finger, (byte)(down ? 1 : 0), x, y, pressure) == 0)
            throw new InvalidOperationException($"SDL_SetJoystickVirtualTouchpad({finger}) 失败: {Sdl.Error()}");
        Sdl.SDL_UpdateJoysticks();
    }

    /// <summary>只调用 SDL_UpdateJoysticks，不改变输入（模拟状态保持）。</summary>
    public void Pump() => Sdl.SDL_UpdateJoysticks();

    public void ReleaseAll()
    {
        EnsureAlive();
        for (int i = 0; i < NumButtons; i++)
            Sdl.SDL_SetJoystickVirtualButton(_joystick, i, 0);
        for (int i = 0; i < NumAxes; i++)
        {
            // SDL Gamepad 扳机轴的中立原始值是 -32768（映射后为 0）；摇杆轴中立是 0。
            short neutral = i >= Sdl.AXIS_LEFT_TRIGGER ? short.MinValue : (short)0;
            Sdl.SDL_SetJoystickVirtualAxis(_joystick, i, neutral);
        }
        for (int i = 0; i < NumFingers; i++)
            Sdl.SDL_SetJoystickVirtualTouchpad(_joystick, 0, i, 0, 0, 0, 0);
        Sdl.SDL_UpdateJoysticks();
    }

    // ---------------- 回读（测试注入层自检） ----------------

    public bool ReadJoystickButton(int button) => Sdl.SDL_GetJoystickButton(_joystick, button) != 0;
    public short ReadJoystickAxis(int axis) => Sdl.SDL_GetJoystickAxis(_joystick, axis);

    // SDL_OpenGamepad 会把扳机输入轴的 zero 重置为 -32768（见 SDL_gamepad.c 的
    // "Set the zero point for triggers"）。若每次读取都重新打开，刚注入的扳机值会被清零；
    // 因此测试端保持一个复用的 gamepad 句柄。生产 SdlGamepad 同样应保持打开。
    private IntPtr _readGamepad;

    private IntPtr EnsureReadGamepad()
    {
        EnsureAlive();
        if (_readGamepad == IntPtr.Zero)
        {
            _readGamepad = Sdl.SDL_OpenGamepad(InstanceId);
            if (_readGamepad == IntPtr.Zero) throw new InvalidOperationException($"SDL_OpenGamepad 失败: {Sdl.Error()}");
        }
        return _readGamepad;
    }

    public bool ReadGamepadButton(int button) => Sdl.SDL_GetGamepadButton(EnsureReadGamepad(), button) != 0;

    public short ReadGamepadAxis(int axis) => Sdl.SDL_GetGamepadAxis(EnsureReadGamepad(), axis);

    /// <summary>通过 SDL Gamepad API 回读触摸板手指状态（SDL_GetGamepadTouchpadFinger）。</summary>
    public (bool Ok, bool Down, float X, float Y, float Pressure) ReadTouchpad(int finger, int touchpad = 0)
    {
        byte ok = Sdl.SDL_GetGamepadTouchpadFinger(EnsureReadGamepad(), touchpad, finger, out byte down, out float x, out float y, out float p);
        return (ok != 0, down != 0, x, y, p);
    }

    public int NumTouchpads
    {
        get
        {
            IntPtr gp = EnsureReadGamepad();
            return Sdl.SDL_GetNumGamepadTouchpads(gp);
        }
    }

    public int NumTouchpadFingers(int touchpad = 0)
    {
        IntPtr gp = EnsureReadGamepad();
        return Sdl.SDL_GetNumGamepadTouchpadFingers(gp, touchpad);
    }

    /// <summary>用测试自己打开的句柄触发 SDL_RumbleJoystick，验证回调捕获链路。</summary>
    public void TriggerRumbleForSelfTest(ushort low, ushort high)
    {
        EnsureAlive();
        if (Sdl.SDL_RumbleJoystick(_joystick, low, high, 1000) == 0)
            throw new InvalidOperationException($"SDL_RumbleJoystick 自检失败: {Sdl.Error()}");
    }

    /// <summary>用测试自己打开的句柄触发 SDL_RumbleJoystickTriggers，验证回调捕获链路。</summary>
    public void TriggerTriggerRumbleForSelfTest(ushort left, ushort right)
    {
        EnsureAlive();
        if (Sdl.SDL_RumbleJoystickTriggers(_joystick, left, right, 1000) == 0)
            throw new InvalidOperationException($"SDL_RumbleJoystickTriggers 自检失败: {Sdl.Error()}");
    }

    private void ReleaseNativeResources()
    {
        if (_joystick != IntPtr.Zero && !Detached)
        {
            Sdl.SDL_CloseJoystick(_joystick);
            _joystick = IntPtr.Zero;
        }
        if (_nameMem != IntPtr.Zero) { Marshal.FreeCoTaskMem(_nameMem); _nameMem = IntPtr.Zero; }
        if (_touchpadsMem != IntPtr.Zero) { Marshal.FreeHGlobal(_touchpadsMem); _touchpadsMem = IntPtr.Zero; }
        if (_self.IsAllocated) _self.Free();
    }

    /// <summary>只分离（模拟拔出）；可重复调用。dispose 时若尚未分离会先分离。</summary>
    public void Detach()
    {
        if (_disposed || Detached) return;
        Detached = true;
        if (_readGamepad != IntPtr.Zero) { Sdl.SDL_CloseGamepad(_readGamepad); _readGamepad = IntPtr.Zero; }
        Sdl.SDL_CloseJoystick(_joystick);
        _joystick = IntPtr.Zero;
        Sdl.SDL_DetachVirtualJoystick(InstanceId);
        Sdl.SDL_UpdateJoysticks();
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (!Detached)
        {
            Detached = true;
            if (_readGamepad != IntPtr.Zero) { Sdl.SDL_CloseGamepad(_readGamepad); _readGamepad = IntPtr.Zero; }
            if (_joystick != IntPtr.Zero) { Sdl.SDL_CloseJoystick(_joystick); _joystick = IntPtr.Zero; }
            Sdl.SDL_DetachVirtualJoystick(InstanceId);
            Sdl.SDL_UpdateJoysticks();
        }
        _disposed = true;
        ReleaseNativeResources();
    }
}
