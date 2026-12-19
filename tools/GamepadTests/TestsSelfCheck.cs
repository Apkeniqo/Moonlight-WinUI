using System.Runtime.InteropServices;
using MoonlightWinUI;

namespace GamepadTests;

/// <summary>SDL 注入层自检：不依赖生产代码，先证明测试替身本身可信。</summary>
internal static partial class Tests
{
    private static IEnumerable<string> DisabledHintNames() => new[]
    {
        "SDL_JOYSTICK_DIRECTINPUT", "SDL_JOYSTICK_WGI", "SDL_JOYSTICK_RAWINPUT", "SDL_JOYSTICK_HIDAPI",
        "SDL_JOYSTICK_GAMEINPUT", "SDL_XINPUT_ENABLED", "SDL_JOYSTICK_HIDAPI_XBOX", "SDL_JOYSTICK_HIDAPI_PS5",
        "SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS",
    };

    private static void SdlIsolationSelfCheck()
    {
        string version = SdlSession.CheckDllVersion();
        Check.True(version.StartsWith($"{SdlSession.MinMajor}."), $"SDL3.dll 文件版本 {version} 应为 SDL3");
        SdlSession.EnsureInitialized();
        foreach (var h in DisabledHintNames())
            Check.Equal("0", Sdl.SDL_GetHint(h), $"隔离 hint {h} 应生效为 0");
        var visible = SdlSession.EnumerateVisible();
        Check.Equal(0, visible.Length, "未附加虚拟设备时可见摇杆数（真实设备必须不可见）");
        Check.True((Sdl.SDL_WasInit(Sdl.INIT_GAMEPAD) & Sdl.INIT_GAMEPAD) != 0, "SDL_INIT_GAMEPAD 应已初始化");
    }

    private static void VirtualInjectionSelfCheck()
    {
        SdlSession.EnsureInitialized();
        {
            using var xb = VirtualGamepad.Attach("Xbox Wireless Controller", 0x045e, 0x0b12, nfingers: 0);
            using var ps = VirtualGamepad.Attach("DualSense Wireless Controller", 0x054c, 0x0ce6, nfingers: 2);

            var visible = SdlSession.EnumerateVisible();
            Check.Equal(2, visible.Length, "附加两个虚拟设备后的可见摇杆数");
            Check.True(visible.All(v => v.Virtual), "所有可见摇杆都必须是 SDL 虚拟设备");
            Check.Equal(xb.InstanceId, visible[0].Id, "第一个可见设备 id 应是 Xbox 虚拟设备");
            Check.Equal(Sdl.JOYSTICK_TYPE_GAMEPAD, visible[0].JoystickType, "Xbox joystick type");
            Check.Equal(3, visible[0].GamepadType, "Xbox gamepad type 应为 XBOXONE(3)");
            Check.Equal((ushort)0x045e, visible[0].Vendor, "Xbox vendor");
            Check.Equal(0x054c, (int)visible[1].Vendor, "PS5 vendor");
            Check.Equal(6, visible[1].GamepadType, "PS5 gamepad type 应为 PS5(6)");
            Check.Equal("DualSense Wireless Controller", visible[1].Name, "PS5 名称");

            // 26 个按钮逐个按下/读回，再释放读回。
            for (int b = 0; b < xb.NumButtons; b++)
            {
                xb.SetButton(b, true);
                Check.True(xb.ReadJoystickButton(b), $"raw 按钮 {b} 按下后应读回 true");
                Check.True(xb.ReadGamepadButton(b), $"映射按钮 {b} 按下后应读回 true");
            }
            xb.ReleaseAll();
            for (int b = 0; b < xb.NumButtons; b++)
            {
                Check.False(xb.ReadJoystickButton(b), $"raw 按钮 {b} 释放后应读回 false");
                Check.False(xb.ReadGamepadButton(b), $"映射按钮 {b} 释放后应读回 false");
            }

            // 摇杆轴：raw 与映射后的 gamepad 轴一致（含极值）。
            foreach (short v in new short[] { short.MinValue, (short)-16384, (short)0, (short)16384, short.MaxValue })
            {
                for (int a = 0; a < 4; a++)
                {
                    xb.SetAxis(a, v);
                    Check.Equal(v, xb.ReadJoystickAxis(a), $"raw 轴 {a} 读回");
                    Check.Equal(v, xb.ReadGamepadAxis(a), $"gamepad 轴 {a} 读回");
                }
            }
            xb.ReleaseAll();

            // 扳机：用 SDL Gamepad API 时 raw -32768 → 0，raw 32767 → 32767（默认映射把输入线性映射到 0..32767）。
            xb.SetAxis(Sdl.AXIS_LEFT_TRIGGER, short.MinValue);
            xb.SetAxis(Sdl.AXIS_RIGHT_TRIGGER, short.MinValue);
            Check.Equal((short)0, xb.ReadGamepadAxis(Sdl.AXIS_LEFT_TRIGGER), "扳机 raw=-32768 映射值");
            Check.Equal((short)0, xb.ReadGamepadAxis(Sdl.AXIS_RIGHT_TRIGGER), "右扳机 raw=-32768 映射值");
            xb.SetAxis(Sdl.AXIS_LEFT_TRIGGER, short.MaxValue);
            xb.SetAxis(Sdl.AXIS_RIGHT_TRIGGER, short.MaxValue);
            Check.Equal(short.MaxValue, xb.ReadJoystickAxis(Sdl.AXIS_LEFT_TRIGGER), "左扳机 raw 满值");
            Check.Equal(short.MaxValue, xb.ReadGamepadAxis(Sdl.AXIS_LEFT_TRIGGER), "左扳机映射满值");
            Check.Equal(short.MaxValue, xb.ReadGamepadAxis(Sdl.AXIS_RIGHT_TRIGGER), "右扳机映射满值");
            xb.ReleaseAll();

            // 触摸板：PS5 双指；Xbox 模型没有触摸板。
            Check.Equal(0, xb.NumTouchpads, "Xbox 模型触摸板数");
            Check.Equal(1, ps.NumTouchpads, "PS5 模型触摸板数");
            Check.Equal(2, ps.NumTouchpadFingers(), "PS5 模型触摸板手指槽数");
            ps.SetTouchpad(0, true, 0.25f, 0.75f, 0.5f);
            var f0 = ps.ReadTouchpad(0);
            Check.True(f0.Ok && f0.Down, "PS5 手指 0 应按下");
            Check.Near(0.25f, f0.X, 1e-4f, "触摸 x");
            Check.Near(0.75f, f0.Y, 1e-4f, "触摸 y");
            Check.Near(0.5f, f0.Pressure, 1e-4f, "触摸压力");
            Check.False(ps.ReadTouchpad(1).Down, "手指 1 初始未按下");
            ps.SetTouchpad(1, true, 0.8f, 0.2f, 0.9f);
            var f1 = ps.ReadTouchpad(1);
            Check.True(f1.Ok && f1.Down, "PS5 手指 1 应按下");
            Check.Near(0.8f, f1.X, 1e-4f, "第二指 x");
            Check.Near(0.2f, f1.Y, 1e-4f, "第二指 y");
            Check.Near(0.9f, f1.Pressure, 1e-4f, "第二指压力");
            ps.SetTouchpad(0, false, 0.25f, 0.75f, 0f);
            Check.False(ps.ReadTouchpad(0).Down, "手指 0 抬起后应未按下");
            Check.True(ps.ReadTouchpad(1).Down, "手指 0 抬起不影响手指 1");

            // 震动回调捕获链路。
            xb.ResetRumbleLog();
            xb.TriggerRumbleForSelfTest(1234, 5678);
            Check.Equal(1, xb.RumbleCount, "Rumble 回调次数");
            Check.Equal((1234, 5678), ((int)xb.LastRumble.Low, (int)xb.LastRumble.High), "Rumble 回调参数");
            xb.TriggerTriggerRumbleForSelfTest(11, 22);
            Check.Equal(1, xb.TriggerRumbleCount, "RumbleTriggers 回调次数");
            Check.Equal((11, 22), ((int)xb.LastTriggerRumble.Left, (int)xb.LastTriggerRumble.Right), "RumbleTriggers 回调参数");

            ps.ReleaseAll();
            xb.Detach();
            Check.Equal(1, SdlSession.EnumerateVisible().Length, "分离 Xbox 后应只剩 PS5");
            Check.Equal(ps.InstanceId, SdlSession.EnumerateVisible()[0].Id, "剩余设备应为 PS5");
            ps.SetButton(Sdl.BTN_EAST, true);
            Check.True(ps.ReadJoystickButton(Sdl.BTN_EAST), "Xbox 拔出后 PS5 仍可注入");
        }

        // using 结束后虚拟设备已全部断开。
        Check.Equal(0, SdlSession.EnumerateVisible().Length, "释放虚拟设备后可见摇杆数应为 0");
    }
}
