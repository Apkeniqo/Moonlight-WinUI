using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GamepadTests;

internal readonly record struct VisibleJoystick(uint Id, bool Virtual, int JoystickType, int GamepadType, ushort Vendor, ushort Product, string Name);

/// <summary>
/// 测试进程的 SDL 环境：只启用虚拟摇杆，禁用全部真实设备后端。
/// 任何真实摇杆一旦被 SDL 枚举到，测试立刻失败而不是继续操作它。
/// 不锁死 DLL 小版本：只要求 SDL3 >= 3.2（虚拟摇杆与 Gamepad 触摸板 API 的最低版本），
/// 以后仓库升级 SDL3 可直接运行。当前仓库 DLL 文件版本为 3.4.18。
/// </summary>
internal static class SdlSession
{
    /// <summary>需要的最低 SDL3 版本（SDL_ATTACH_VIRTUAL_JOYSTICK / GetGamepadTouchpadFinger 自 3.2.0 起提供）。</summary>
    public const int MinMajor = 3, MinMinor = 2;

    // 这些 hint 让 SDL 的 Windows 真实手柄后端（DirectInput/XInput/WGI/RawInput/HIDAPI/GameInput）全部不启动。
    // 虚拟摇杆由 SDL 虚拟驱动直接维护，不受影响。
    private static readonly string[] DisabledHints =
    {
        "SDL_JOYSTICK_DIRECTINPUT",
        "SDL_JOYSTICK_WGI",
        "SDL_JOYSTICK_RAWINPUT",
        "SDL_JOYSTICK_RAWINPUT_CORRELATE_XINPUT",
        "SDL_JOYSTICK_HIDAPI",
        "SDL_JOYSTICK_GAMEINPUT",
        "SDL_XINPUT_ENABLED",
        "SDL_JOYSTICK_HIDAPI_XBOX",
        "SDL_JOYSTICK_HIDAPI_PS3",
        "SDL_JOYSTICK_HIDAPI_PS4",
        "SDL_JOYSTICK_HIDAPI_PS5",
        "SDL_JOYSTICK_HIDAPI_SWITCH",
        "SDL_JOYSTICK_HIDAPI_WII",
        "SDL_JOYSTICK_HIDAPI_GAMECUBE",
        "SDL_HIDAPI_LIBUSB",
        "SDL_HIDAPI_UDEV",
        "SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS",
    };

    private static int s_ownedInits;

    /// <summary>必须在进程加载 SDL3.dll / 任何 SDL API 之前调用：用环境变量冻结隔离配置。</summary>
    public static void InstallEnvironment()
    {
        foreach (var h in DisabledHints) Environment.SetEnvironmentVariable(h, "0");
        Environment.SetEnvironmentVariable("SDL_VIDEODRIVER", "dummy");
        Environment.SetEnvironmentVariable("SDL_AUDIODRIVER", "dummy");

        // 生产 Sdl3.Initialize 会用 OVERRIDE 优先级把 SDL_JOYSTICK_HIDAPI_PS5 设为 1、ENHANCED_REPORTS 设为 1
        // （为真实蓝牙 DualSense 准备），这会压过上面的环境变量。HIDAPI 总驱动初始化并不检查 SDL_JOYSTICK_HIDAPI，
        // 因此再在 HIDAPI 枚举层忽略所有手柄厂商的 HID 设备，保证即使接着真实 PS5/Xbox 也不会被枚举/打开。
        // 该 hint 生产不会覆盖；SDL_HIDAPI_IGNORE_DEVICES 只支持 VID/PID 字符串（无通配符），按厂商忽略。
        string[] controllerVendors =
        {
            "054c", // Sony (DualSense/DS4/DS3) —— 生产显式开启 HIDAPI_PS5 的缺口
            "045e", // Microsoft Xbox
            "057e", // Nintendo
            "0f0d", // Hori
            "28de", // Valve
            "20d6", // PowerA
            "2dc8", // 8BitDo
            "0e6f", // PDP
            "24c6", // PDP / PowerA
            "1430", // RedOctane / Activision
            "12ab", "1bad", "046d", "1038", "1949", "0b05", "0f0d",
        };
        Environment.SetEnvironmentVariable("SDL_HIDAPI_IGNORE_DEVICES",
            string.Join(",", controllerVendors.Distinct().Select(v => $"0x{v}/0x0000")));
        Environment.SetEnvironmentVariable("SDL_HIDAPI_ENUMERATE_ONLY_CONTROLLERS", "1");
    }

    public static string DllPath => Path.Combine(AppContext.BaseDirectory, "SDL3.dll");

    /// <summary>
    /// 用文件元数据读取 SDL3.dll 版本（不依赖 SDL_GetVersion：该导出存在，但在仓库 3.4.18 DLL 上
    /// 实测写回 0.0.0，原因未明，记为已知症状）。只要求 SDL3 >= 3.2，不锁死具体小版本。
    /// </summary>
    public static string CheckDllVersion()
    {
        if (!File.Exists(DllPath)) throw new InvalidOperationException($"找不到 {DllPath}");
        var fvi = FileVersionInfo.GetVersionInfo(DllPath);
        string actual = $"{fvi.FileMajorPart}.{fvi.FileMinorPart}.{fvi.FileBuildPart}";
        if (fvi.FileMajorPart != MinMajor || fvi.FileMinorPart < MinMinor)
            throw new InvalidOperationException($"SDL3.dll 文件版本 {actual} 过低，需要 SDL {MinMajor}.{MinMinor}+ ({DllPath})");
        return actual;
    }

    private static void SetHints()
    {
        foreach (var h in DisabledHints)
        {
            byte ok = Sdl.SDL_SetHint(h, "0");
            if (ok == 0) throw new InvalidOperationException($"SDL_SetHint({h}, 0) 失败: {Sdl.Error()}");
        }
    }

    /// <summary>确保 SDL joystick/gamepad 子系统已初始化（hints 已生效），并确认没有真实设备。</summary>
    public static void EnsureInitialized()
    {
        SetHints();
        bool joystickReady = (Sdl.SDL_WasInit(Sdl.INIT_JOYSTICK) & Sdl.INIT_JOYSTICK) != 0;
        bool gamepadReady = (Sdl.SDL_WasInit(Sdl.INIT_GAMEPAD) & Sdl.INIT_GAMEPAD) != 0;
        if (!joystickReady || !gamepadReady)
        {
            if (Sdl.SDL_Init(Sdl.INIT_GAMEPAD) == 0)
                throw new InvalidOperationException($"SDL_Init(SDL_INIT_GAMEPAD) 失败: {Sdl.Error()}");
            s_ownedInits++;
        }
        var visible = EnumerateVisible();
        var real = visible.Where(v => !v.Virtual).ToArray();
        if (real.Length != 0)
            throw new InvalidOperationException("隔离失败：SDL 枚举到真实摇杆，测试中止: " + string.Join("; ", real.Select(r => $"{r.Name} vendor=0x{r.Vendor:x4} product=0x{r.Product:x4}")));
    }

    /// <summary>
    /// 只在整套测试结束时调用：释放测试进程持有的那一份 SDL_Init。
    /// 用例之间不 Quit，这样 Runner 能在 SDL 仍存活时检查虚拟设备是否全部分离（泄漏检测）。
    /// 生产代码的 SDL_InitSubSystem/QuitSubSystem 与测试的 SDL_Init 引用计数互不干扰。
    /// </summary>
    public static void Shutdown()
    {
        while (s_ownedInits > 0)
        {
            Sdl.SDL_Quit();
            s_ownedInits--;
        }
    }

    public static VisibleJoystick[] EnumerateVisible()
    {
        IntPtr p = Sdl.SDL_GetJoysticks(out int n);
        if (p == IntPtr.Zero) return Array.Empty<VisibleJoystick>();
        try
        {
            var result = new List<VisibleJoystick>(Math.Max(n, 0));
            for (int i = 0; i < n; i++)
            {
                uint id = (uint)Marshal.ReadInt32(p, i * 4);
                result.Add(new VisibleJoystick(
                    id,
                    Sdl.SDL_IsJoystickVirtual(id) != 0,
                    Sdl.SDL_GetJoystickTypeForID(id),
                    Sdl.SDL_GetGamepadTypeForID(id),
                    Sdl.SDL_GetJoystickVendorForID(id),
                    Sdl.SDL_GetJoystickProductForID(id),
                    Marshal.PtrToStringUTF8(Sdl.SDL_GetJoystickNameForID(id)) ?? ""));
            }
            return result.ToArray();
        }
        finally { Sdl.SDL_free(p); }
    }
}
