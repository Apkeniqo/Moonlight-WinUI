using MoonlightWinUI;

namespace GamepadTests;

/// <summary>枚举/能力/开关 与 按钮映射 用例（全部驱动真实 GamepadInput→GamepadRouter→SdlGamepad→SDL 虚拟手柄）。</summary>
internal static partial class Tests
{
    // ---------------- 枚举 / 类型 / 能力 / 开关 ----------------

    private static void EnumerationFullFlow()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        var ps = rig.Ps5();

        int mask = rig.Prepare();
        Check.Equal(0x3, mask, "Prepare 返回的初始活动槽位位图（Xbox→slot0, PS5→slot1）");
        Check.Equal(0, Arrivals().Length, "Prepare 不应调用 Arrival");
        Check.Equal(0, Sends().Length, "Prepare 不应调用 Send");

        rig.Tick();

        var arr = Arrivals();
        Check.Equal(2, arr.Length, "首帧 Arrival 次数");
        Check.Equal(new ArrivalRecord(0, 0x1, TypeXbox, XboxSupportedButtons, XboxCaps), arr[0], "slot0 Xbox Arrival 记录");
        Check.Equal(new ArrivalRecord(1, 0x3, TypePs, Ps5SupportedButtons, Ps5Caps), arr[1], "slot1 PS5 Arrival 记录");

        var sends = Sends();
        Check.Equal(2, sends.Length, "首帧每槽应各发送一次当前（中立）状态");
        Check.Equal(0, sends[0].Slot, "第一个 Send 应属 slot0");
        CheckNeutral(sends[0], 0x3, "slot0 首帧");
        Check.Equal(1, sends[1].Slot, "第二个 Send 应属 slot1");
        CheckNeutral(sends[1], 0x3, "slot1 首帧");
    }

    private static void EnumerationOnlyXbox()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        Check.Equal(0x1, rig.Prepare(), "仅 Xbox：Prepare 位图");
        rig.Tick();
        var arr = Arrivals();
        Check.Equal(1, arr.Length, "仅 Xbox：Arrival 次数");
        Check.Equal(new ArrivalRecord(0, 1, TypeXbox, XboxSupportedButtons, XboxCaps), arr[0], "仅 Xbox Arrival 记录");
        Check.True((arr[0].Caps & CapTouchpad) == 0, "Xbox 模型不应上报 TOUCHPAD 能力");
        Check.True((arr[0].Buttons & FlagTouchpad) == 0, "Xbox 能力按钮位不应含 TOUCHPAD");
        var s = Sends();
        Check.Equal(1, s.Length, "仅 Xbox：Send 次数");
        CheckNeutral(s[0], 1, "仅 Xbox 首帧");
    }

    private static void EnumerationOnlyPs5()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        Check.Equal(0x1, rig.Prepare(), "仅 PS5：Prepare 位图（第一个可用槽仍是 slot0）");
        rig.Tick();
        var arr = Arrivals();
        Check.Equal(1, arr.Length, "仅 PS5：Arrival 次数");
        Check.Equal(new ArrivalRecord(0, 1, TypePs, Ps5SupportedButtons, Ps5Caps), arr[0], "仅 PS5 Arrival 记录");
        var s = Sends();
        Check.Equal(1, s.Length, "仅 PS5：Send 次数");
        CheckNeutral(s[0], 1, "仅 PS5 首帧");
    }

    private static void SwitchXboxDisabled()
    {
        using var rig = new Rig(xboxEnabled: false, dualSenseEnabled: true);
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        Check.Equal(0x1, rig.Prepare(), "关闭 Xbox：Prepare 只应包含 PS5 的槽");
        rig.Tick();

        var arr = Arrivals();
        Check.Equal(1, arr.Length, "关闭 Xbox：只应有一个 Arrival（PS5）");
        Check.Equal(0, arr[0].Slot, "关闭 Xbox：PS5 仍是 slot0");
        Check.Equal(TypePs, arr[0].Type, "关闭 Xbox：Arrival 类型应为 PS");

        // Xbox 输入被完全忽略：不产生新 Send。
        int before = Sends().Length;
        xb.SetButton(Sdl.BTN_SOUTH, true);
        rig.Tick();
        Check.Equal(before, Sends().Length, "关闭 Xbox：被屏蔽的 Xbox 按键不应产生 Send");

        // PS5 正常可用。
        ps.SetButton(Sdl.BTN_EAST, true);
        rig.Tick();
        var ns = SendsSince(before, 0);
        Check.Equal(1, ns.Length, "关闭 Xbox：PS5 按键应产生 Send");
        Check.Equal(FlagB, ns[0].Buttons, "关闭 Xbox：PS5 按键位");
    }

    private static void SwitchPsDisabled()
    {
        using var rig = new Rig(xboxEnabled: true, dualSenseEnabled: false);
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        Check.Equal(0x1, rig.Prepare(), "关闭 PS：Prepare 只应包含 Xbox 的槽");
        rig.Tick();

        var arr = Arrivals();
        Check.Equal(1, arr.Length, "关闭 PS：只应有一个 Arrival（Xbox）");
        Check.Equal(TypeXbox, arr[0].Type, "关闭 PS：Arrival 类型应为 Xbox");

        int beforeSend = Sends().Length;
        int beforeTouch = Touches().Length;
        ps.SetButton(Sdl.BTN_SOUTH, true);
        ps.SetButton(Sdl.BTN_TOUCHPAD, true);
        ps.SetTouchpad(0, true, 0.3f, 0.4f, 0.5f);
        rig.Tick();
        Check.Equal(beforeSend, Sends().Length, "关闭 PS：被屏蔽的 PS5 按键不应产生 Send");
        Check.Equal(beforeTouch, Touches().Length, "关闭 PS：被屏蔽的 PS5 触摸不应产生 Touch");

        xb.SetButton(Sdl.BTN_NORTH, true);
        rig.Tick();
        Check.Equal(FlagY, LastSend(0).Buttons, "关闭 PS：Xbox 仍可正常上报");
    }

    private static void SwitchBothDisabled()
    {
        using var rig = new Rig(xboxEnabled: false, dualSenseEnabled: false);
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        Check.Equal(0, rig.Prepare(), "两类都关：Prepare 应返回 0");
        xb.SetButton(Sdl.BTN_SOUTH, true);
        ps.SetTouchpad(0, true, 0.5f, 0.5f, 0.5f);
        rig.Tick();
        rig.Tick(false);
        Check.Equal(0, Arrivals().Length, "两类都关：不应有 Arrival");
        Check.Equal(0, Sends().Length, "两类都关：不应有 Send");
        Check.Equal(0, Touches().Length, "两类都关：不应有 Touch");
    }

    // ---------------- 按钮映射 ----------------

    // SDL 按钮索引 → Limelight 按钮位（全部 26 个 SDL 按钮）
    private static readonly (int Sdl, int Flag, string Name)[] XboxButtonMap =
    {
        (Sdl.BTN_SOUTH, FlagA, "A/SOUTH"),
        (Sdl.BTN_EAST, FlagB, "B/EAST"),
        (Sdl.BTN_WEST, FlagX, "X/WEST"),
        (Sdl.BTN_NORTH, FlagY, "Y/NORTH"),
        (Sdl.BTN_BACK, FlagBack, "BACK"),
        (Sdl.BTN_GUIDE, FlagSpecial, "GUIDE/SPECIAL"),
        (Sdl.BTN_START, FlagPlay, "START/PLAY"),
        (Sdl.BTN_LEFT_STICK, FlagLsClick, "LS 点击"),
        (Sdl.BTN_RIGHT_STICK, FlagRsClick, "RS 点击"),
        (Sdl.BTN_LEFT_SHOULDER, FlagLb, "LB"),
        (Sdl.BTN_RIGHT_SHOULDER, FlagRb, "RB"),
        (Sdl.BTN_DPAD_UP, FlagUp, "上"),
        (Sdl.BTN_DPAD_DOWN, FlagDown, "下"),
        (Sdl.BTN_DPAD_LEFT, FlagLeft, "左"),
        (Sdl.BTN_DPAD_RIGHT, FlagRight, "右"),
        (Sdl.BTN_MISC1, FlagMisc, "MISC1"),
        (Sdl.BTN_MISC2, FlagMisc, "MISC2"),
        (Sdl.BTN_MISC3, FlagMisc, "MISC3"),
        (Sdl.BTN_MISC4, FlagMisc, "MISC4"),
        (Sdl.BTN_MISC5, FlagMisc, "MISC5"),
        (Sdl.BTN_MISC6, FlagMisc, "MISC6"),
        (Sdl.BTN_RIGHT_PADDLE1, FlagPaddle1, "右背键1/RightPaddle1"),
        (Sdl.BTN_RIGHT_PADDLE2, FlagPaddle2, "右背键2/RightPaddle2"),
        (Sdl.BTN_LEFT_PADDLE1, FlagPaddle3, "左背键1/LeftPaddle1"),
        (Sdl.BTN_LEFT_PADDLE2, FlagPaddle4, "左背键2/LeftPaddle2"),
    };

    private static void XboxButtonMappingPressRelease()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();

        foreach (var (sdl, flag, name) in XboxButtonMap)
        {
            int before = Sends().Length;
            xb.SetButton(sdl, true);
            rig.Tick();
            var down = SendsSince(before, 0);
            Check.Equal(1, down.Length, $"Xbox 按下 {name} 应产生一次 Send");
            Check.Equal(flag, down[0].Buttons, $"Xbox 按下 {name} 的完整 buttons 值");
            Check.Equal(1, down[0].Mask, $"Xbox 按下 {name} 的 mask");

            before = Sends().Length;
            xb.SetButton(sdl, false);
            rig.Tick();
            var up = SendsSince(before, 0);
            Check.Equal(1, up.Length, $"Xbox 释放 {name} 应产生一次 Send");
            Check.Equal(0, up[0].Buttons, $"Xbox 释放 {name} 后 buttons 应完全归零");

            // 再按一次，确认释放后可重新上报（不吞边沿）。
            before = Sends().Length;
            xb.SetButton(sdl, true);
            rig.Tick();
            Check.Equal(flag, SendsSince(before, 0).Single().Buttons, $"Xbox 再次按下 {name}");
            xb.SetButton(sdl, false);
            rig.Tick();
        }
    }

    private static void Ps5ButtonsNoExtraMisc()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        // 全部 25 个映射按钮 + PS5 专属 TOUCHPAD 键；完整 buttons 值必须精确等于单个 Limelight 位。
        var map = XboxButtonMap.Append((Sdl.BTN_TOUCHPAD, FlagTouchpad, "TOUCHPAD 点击")).ToArray();
        foreach (var (sdl, flag, name) in map)
        {
            int before = Sends().Length;
            ps.SetButton(sdl, true);
            rig.Tick();
            var down = SendsSince(before, 0);
            Check.Equal(1, down.Length, $"PS5 按下 {name} 应产生一次 Send");
            Check.Equal(flag, down[0].Buttons, $"PS5 按下 {name} 的完整 buttons 值");
            Check.True((down[0].Buttons & FlagMisc) == 0 || flag == FlagMisc,
                $"PS5 按下 {name} 的完整 buttons=0x{down[0].Buttons:X} 不得额外包含 MISC(0x200000)");

            before = Sends().Length;
            ps.SetButton(sdl, false);
            rig.Tick();
            var up = SendsSince(before, 0);
            Check.Equal(1, up.Length, $"PS5 释放 {name} 应产生一次 Send");
            Check.Equal(0, up[0].Buttons, $"PS5 释放 {name} 后 buttons 应完全归零（不残留 MISC）");
        }

        // Lead 专项：触控板点击 / 四个背键的完整按钮值逐位精确，不含 MISC。
        foreach (var (sdl, expected) in new[]
                 {
                     (Sdl.BTN_TOUCHPAD, FlagTouchpad),
                     (Sdl.BTN_RIGHT_PADDLE1, FlagPaddle1),
                     (Sdl.BTN_RIGHT_PADDLE2, FlagPaddle2),
                     (Sdl.BTN_LEFT_PADDLE1, FlagPaddle3),
                     (Sdl.BTN_LEFT_PADDLE2, FlagPaddle4),
                 })
        {
            int before = Sends().Length;
            ps.SetButton(sdl, true);
            rig.Tick();
            int buttons = SendsSince(before, 0).Single().Buttons;
            Check.Equal(expected, buttons, $"PS5 按钮 {sdl} 完整 buttons");
            Check.Equal(0, buttons & FlagMisc, $"PS5 按钮 {sdl} 不得包含 MISC 位");
            Check.Equal(0, buttons & ~expected, $"PS5 按钮 {sdl} 不得包含任何额外位");
            ps.SetButton(sdl, false);
            rig.Tick();
        }
    }

    private static void XboxTouchpadPlaceholderIgnored()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();

        int before = Sends().Length;
        xb.SetButton(Sdl.BTN_TOUCHPAD, true);
        rig.Tick();
        Check.Equal(before, Sends().Length, "Xbox 的 SDL TOUCHPAD 占位按钮按下不应产生 Send");
        Check.Equal(0, LastSend(0).Buttons, "Xbox buttons 不应含 TOUCHPAD/MISC 位");

        before = Sends().Length;
        xb.SetButton(Sdl.BTN_TOUCHPAD, false);
        rig.Tick();
        Check.Equal(before, Sends().Length, "Xbox 的 SDL TOUCHPAD 占位按钮释放不应产生 Send");
    }

    private static void HoldNoRepeatCombinationAndDedupe()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();

        // 按住不重发
        int before = Sends().Length;
        xb.SetButton(Sdl.BTN_SOUTH, true);
        rig.Tick();
        rig.Tick();
        rig.Tick();
        var ns = SendsSince(before, 0);
        Check.Equal(1, ns.Length, "按住 A 不变时应只在首帧发送一次");
        Check.Equal(FlagA, ns[0].Buttons, "按住 A 的 buttons");

        // 组合键按位或
        before = Sends().Length;
        xb.SetButton(Sdl.BTN_EAST, true);
        rig.Tick();
        Check.Equal(FlagA | FlagB, SendsSince(before, 0).Single().Buttons, "A+B 组合");
        before = Sends().Length;
        xb.SetButton(Sdl.BTN_LEFT_SHOULDER, true);
        rig.Tick();
        Check.Equal(FlagA | FlagB | FlagLb, SendsSince(before, 0).Single().Buttons, "A+B+LB 组合");
        before = Sends().Length;
        xb.SetButton(Sdl.BTN_SOUTH, false);
        rig.Tick();
        Check.Equal(FlagB | FlagLb, SendsSince(before, 0).Single().Buttons, "释放 A 后剩 B+LB");

        // 一次释放多键只发一次（状态变化合并到一帧）
        before = Sends().Length;
        xb.SetButton(Sdl.BTN_EAST, false);
        xb.SetButton(Sdl.BTN_LEFT_SHOULDER, false);
        rig.Tick();
        ns = SendsSince(before, 0);
        Check.Equal(1, ns.Length, "同帧释放多个键应只发送一次");
        Check.Equal(0, ns[0].Buttons, "全部释放后 buttons 归零");

        // 稳定后不重发
        before = Sends().Length;
        rig.Tick();
        rig.Tick();
        Check.Equal(before, Sends().Length, "无变化的多帧不应重复发送");

        // 再次按下可重新上报
        before = Sends().Length;
        xb.SetButton(Sdl.BTN_SOUTH, true);
        rig.Tick();
        Check.Equal(FlagA, SendsSince(before, 0).Single().Buttons, "释放后再次按下 A");
    }

    private static void MiscMultiButtonDedupe()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();

        // 多个 SDL 按钮（MISC1..6）归并到同一个 Limelight MISC 位：
        // 第一个按下置位，其余同时按住不应改变 buttons（不重发），释放其中一个仍保持，全部释放才归零。
        int before = Sends().Length;
        xb.SetButton(Sdl.BTN_MISC1, true);
        rig.Tick();
        var ns = SendsSince(before, 0);
        Check.Equal(1, ns.Length, "MISC1 按下");
        Check.Equal(FlagMisc, ns[0].Buttons, "MISC1 按下后 buttons");

        foreach (int extra in new[] { Sdl.BTN_MISC2, Sdl.BTN_MISC3, Sdl.BTN_MISC4, Sdl.BTN_MISC5, Sdl.BTN_MISC6 })
        {
            before = Sends().Length;
            xb.SetButton(extra, true);
            rig.Tick();
            Check.Equal(before, Sends().Length, $"再按住 MISC 按钮 {extra}：buttons 未变化，不应重发");
            Check.Equal(FlagMisc, LastSend(0).Buttons, $"多个 MISC 同时按住 buttons 仍应为单一位");
        }

        before = Sends().Length;
        xb.SetButton(Sdl.BTN_MISC1, false);
        rig.Tick();
        Check.Equal(before, Sends().Length, "其他 MISC 按钮仍按住时释放 MISC1 不应清零或重发");
        Check.Equal(FlagMisc, LastSend(0).Buttons, "释放部分 MISC 后仍保持 MISC 位");

        // 逐个释放剩余 MISC，只有最后一个释放才产生 buttons=0 的 Send。
        int releasedSends = 0;
        foreach (int extra in new[] { Sdl.BTN_MISC2, Sdl.BTN_MISC3, Sdl.BTN_MISC4, Sdl.BTN_MISC5, Sdl.BTN_MISC6 })
        {
            before = Sends().Length;
            xb.SetButton(extra, false);
            rig.Tick();
            releasedSends += SendsSince(before, 0).Length;
            if (extra != Sdl.BTN_MISC6)
                Check.Equal(FlagMisc, LastSend(0).Buttons, $"仍有 MISC 按钮按住（刚释放 {extra}）");
        }
        Check.Equal(1, releasedSends, "多个 MISC 按钮全部释放过程中应只在最后一位清除时发送一次");
        Check.Equal(0, LastSend(0).Buttons, "全部 MISC 释放后 buttons 归零");
    }
}
