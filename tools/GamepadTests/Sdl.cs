using System.Runtime.InteropServices;

namespace GamepadTests;

/// <summary>
/// SDL3 的最小 P/Invoke 层（只用到虚拟摇杆、状态查询、震动）。
/// ABI 说明：
/// - SDL3 的 C 函数调用约定为 cdecl；C 的 bool / SDL_bool 是 1 字节，
///   这里统一用 byte 接收，避免 .NET 默认把 bool 当成 4 字节 Win32 BOOL。
/// - SDL_JoystickID 是 Uint32；SDL_VirtualJoystickDesc 在 x64 下为 136 字节
///   （3.2.0 起的布局；当前仓库 DLL 文件版本 3.4.18）。
/// - 头文件来自仓库里 3.5.0 的 SDL 快照（deps/pyrowave/.../sdl3/include/SDL3），
///   这里只调用 3.2.0 起就存在的导出；不在 3.4.18 导出的 SDL_IsJoystickGamepad 等新 API 一律不用。
/// - SDL_INIT_JOYSTICK = 0x200，SDL_INIT_GAMEPAD = 0x2000（隐含 JOYSTICK）。
/// </summary>
internal static unsafe class Sdl
{
    public const uint INIT_JOYSTICK = 0x00000200u;
    public const uint INIT_GAMEPAD = 0x00002000u;

    // SDL_JoystickType
    public const ushort JOYSTICK_TYPE_GAMEPAD = 1;

    // SDL_GamepadButton（0 起，按 SDL_gamepad.h 顺序；按钮位图与之对应）
    public const int BTN_SOUTH = 0, BTN_EAST = 1, BTN_WEST = 2, BTN_NORTH = 3;
    public const int BTN_BACK = 4, BTN_GUIDE = 5, BTN_START = 6, BTN_LEFT_STICK = 7, BTN_RIGHT_STICK = 8;
    public const int BTN_LEFT_SHOULDER = 9, BTN_RIGHT_SHOULDER = 10;
    public const int BTN_DPAD_UP = 11, BTN_DPAD_DOWN = 12, BTN_DPAD_LEFT = 13, BTN_DPAD_RIGHT = 14;
    public const int BTN_MISC1 = 15;
    public const int BTN_RIGHT_PADDLE1 = 16, BTN_LEFT_PADDLE1 = 17;
    public const int BTN_RIGHT_PADDLE2 = 18, BTN_LEFT_PADDLE2 = 19;
    public const int BTN_TOUCHPAD = 20;
    public const int BTN_MISC2 = 21, BTN_MISC3 = 22, BTN_MISC4 = 23, BTN_MISC5 = 24, BTN_MISC6 = 25;
    public const int BTN_COUNT = 26;

    // SDL_GamepadAxis
    public const int AXIS_LEFTX = 0, AXIS_LEFTY = 1, AXIS_RIGHTX = 2, AXIS_RIGHTY = 3;
    public const int AXIS_LEFT_TRIGGER = 4, AXIS_RIGHT_TRIGGER = 5;
    public const int AXIS_COUNT = 6;

    [StructLayout(LayoutKind.Sequential)]
    public struct TouchpadDesc
    {
        public ushort nfingers;
        public ushort pad0, pad1, pad2;
    }

    /// <summary>SDL_VirtualJoystickDesc，x64 下 sizeof == 136。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VirtualJoystickDesc
    {
        public uint version;
        public ushort type;
        public ushort padding;
        public ushort vendor_id;
        public ushort product_id;
        public ushort naxes;
        public ushort nbuttons;
        public ushort nballs;
        public ushort nhats;
        public ushort ntouchpads;
        public ushort nsensors;
        public ushort padding2a;
        public ushort padding2b;
        public uint button_mask;
        public uint axis_mask;
        public IntPtr name;
        public IntPtr touchpads;
        public IntPtr sensors;
        public IntPtr userdata;
        public IntPtr Update;
        public IntPtr SetPlayerIndex;
        public IntPtr Rumble;
        public IntPtr RumbleTriggers;
        public IntPtr SetLED;
        public IntPtr SendEffect;
        public IntPtr SetSensorsEnabled;
        public IntPtr Cleanup;
    }

    private const string Lib = "SDL3.dll";

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_Init(uint flags);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern uint SDL_WasInit(uint flags);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void SDL_Quit();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr SDL_GetError();

    // SDL_HINT_PRIORITY: DEFAULT=0, NORMAL=1, OVERRIDE=2。
    // 隔离 hint 必须以 OVERRIDE 写入：生产 Sdl3.Initialize 也会用 OVERRIDE 写它自己的 hints，
    // 普通优先级在其后会被拒绝（SDL_SetHintWithPriority 返回 false）。
    private const int HintOverride = 2;

    [DllImport(Lib, EntryPoint = "SDL_SetHintWithPriority", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern byte SDL_SetHintWithPriorityRaw(IntPtr name, IntPtr value, int priority);

    public static byte SDL_SetHint(string name, string value)
    {
        IntPtr n = Marshal.StringToCoTaskMemUTF8(name);
        IntPtr v = Marshal.StringToCoTaskMemUTF8(value);
        try { return SDL_SetHintWithPriorityRaw(n, v, HintOverride); }
        finally { Marshal.FreeCoTaskMem(n); Marshal.FreeCoTaskMem(v); }
    }

    [DllImport(Lib, EntryPoint = "SDL_GetHint", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr SDL_GetHintInternal(IntPtr name);

    public static string? SDL_GetHint(string name)
    {
        IntPtr n = Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            IntPtr v = SDL_GetHintInternal(n);
            return v == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(v);
        }
        finally { Marshal.FreeCoTaskMem(n); }
    }

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern uint SDL_AttachVirtualJoystick(VirtualJoystickDesc* desc);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_DetachVirtualJoystick(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_IsJoystickVirtual(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr SDL_OpenJoystick(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void SDL_CloseJoystick(IntPtr joystick);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr SDL_OpenGamepad(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void SDL_CloseGamepad(IntPtr gamepad);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr SDL_GetJoysticks(out int count);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern ushort SDL_GetJoystickVendorForID(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern ushort SDL_GetJoystickProductForID(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr SDL_GetJoystickNameForID(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void SDL_free(IntPtr mem);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_SetJoystickVirtualButton(IntPtr joystick, int button, byte down);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_SetJoystickVirtualAxis(IntPtr joystick, int axis, short value);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_SetJoystickVirtualTouchpad(IntPtr joystick, int touchpad, int finger, byte down, float x, float y, float pressure);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void SDL_UpdateJoysticks();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_GetJoystickButton(IntPtr joystick, int button);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern short SDL_GetJoystickAxis(IntPtr joystick, int axis);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_GetGamepadButton(IntPtr gamepad, int button);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern short SDL_GetGamepadAxis(IntPtr gamepad, int axis);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_GetGamepadTouchpadFinger(IntPtr gamepad, int touchpad, int finger, out byte down, out float x, out float y, out float pressure);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int SDL_GetNumGamepadTouchpads(IntPtr gamepad);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int SDL_GetNumGamepadTouchpadFingers(IntPtr gamepad, int touchpad);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int SDL_GetGamepadTypeForID(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int SDL_GetJoystickTypeForID(uint instanceId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_RumbleJoystick(IntPtr joystick, ushort low, ushort high, uint durationMs);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern byte SDL_RumbleJoystickTriggers(IntPtr joystick, ushort left, ushort right, uint durationMs);

    public static string Error()
    {
        IntPtr p = SDL_GetError();
        return p == IntPtr.Zero ? "(null)" : (Marshal.PtrToStringUTF8(p) ?? "(null)");
    }
}
