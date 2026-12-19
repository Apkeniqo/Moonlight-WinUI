using MoonlightWinUI;

namespace GamepadTests;

/// <summary>热插拔、移除失败重试、重连重报、稳定多槽（≤4）、槽满与槽位隔离。</summary>
internal static partial class Tests
{
    private static void HotplugAttachRuntimeAndDetach()
    {
        using var rig = new Rig();
        Check.Equal(0, rig.Prepare(), "无设备时 Prepare=0");
        rig.Tick();
        Check.Equal(0, Arrivals().Length, "无设备时无 Arrival");
        Check.Equal(0, Sends().Length, "无设备时无 Send");

        // 运行中接入：枚举节流 ~200ms，等过窗口再 Tick。
        var xb = rig.Xbox();
        WaitForHotplugScan();
        rig.Tick();
        var arr = Arrivals();
        Check.Equal(1, arr.Length, "运行中接入应产生 Arrival");
        Check.Equal(new ArrivalRecord(0, 0x1, TypeXbox, XboxSupportedButtons, XboxCaps), arr[0], "运行中接入 Xbox 的 Arrival");
        var s = Sends();
        Check.Equal(1, s.Length, "接入后应立即发送当前状态");
        CheckNeutral(s[0], 0x1, "接入首帧");

        xb.SetButton(Sdl.BTN_SOUTH, true);
        rig.Tick();
        Check.Equal(FlagA, LastSend(0).Buttons, "接入后输入立即可用");

        // 运行中拔出（按键仍按住）
        int sendsBefore = Sends().Length;
        int arrBefore = Arrivals().Length;
        xb.Detach();
        rig.Tick();
        var ns = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, ns.Length, "拔出已注册设备应只发送一次移除通知");
        Check.Equal(0, ns[0].Slot, "移除通知 controllerNumber 应为该槽");
        CheckNeutral(ns[0], 0x0, "拔出移除通知（从 mask 0x1 清位，全部状态为 0）");
        Check.Equal(arrBefore, Arrivals().Length, "拔出不应再产生 Arrival");

        // 槽释放后再次接入，仍取最小空闲槽 0 并重新 Arrival（重连重报）。
        var xb2 = rig.Xbox("Xbox 重连");
        WaitForHotplugScan();
        rig.Tick();
        var arr2 = Arrivals().Skip(arrBefore).ToArray();
        Check.Equal(1, arr2.Length, "重连应重新 Arrival");
        Check.Equal(new ArrivalRecord(0, 0x1, TypeXbox, XboxSupportedButtons, XboxCaps), arr2[0], "重连复用原槽 0 并重报 Arrival");
        CheckNeutral(LastSend(0), 0x1, "重连后当前状态（新设备中立）");
        Check.Equal(1, SendsOf(0).Count(x => x.Buttons == 0 && x.Mask == 0), "仅一次移除通知记录");

        xb2.SetButton(Sdl.BTN_EAST, true);
        rig.Tick();
        Check.Equal(FlagB, LastSend(0).Buttons, "重连后新设备输入可用");
    }

    private static void RemovalFailureRetriesAndHoldsSlot()
    {
        using var rig = new Rig();
        var a = rig.Xbox("Xbox A");
        var b = rig.Xbox("Xbox B");
        Check.Equal(0x3, rig.Prepare(), "两设备 Prepare=0x3");
        rig.Tick();
        Check.Equal(2, Arrivals().Length, "两设备首帧 Arrival");

        // 移除通知失败：下个 Tick 重试，槽位暂不释放。
        GamepadBridge.SendResult = -7;
        int sendsBefore = Sends().Length;
        int arrBefore = Arrivals().Length;
        a.Detach();
        rig.Tick();
        var ns = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, ns.Length, "移除通知失败时本帧只应尝试一次移除 Send");
        Check.Equal(0, ns[0].Slot, "失败的移除通知属 slot0");
        CheckNeutral(ns[0], 0x2, "移除通知 mask=0x2 全零");
        Check.Equal(arrBefore, Arrivals().Length, "移除失败不应释放槽后再 Arrival");

        sendsBefore = Sends().Length;
        rig.Tick();
        ns = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, ns.Length, "下个 Tick 应重试移除通知");
        Check.Equal(0, ns[0].Slot, "重试仍是 slot0");
        CheckNeutral(ns[0], 0x2, "重试移除通知 mask=0x2 全零");
        Check.Equal(arrBefore, Arrivals().Length, "重试仍失败时槽位保持占用");

        // 失败期间接入新设备：不能占用待移除的 slot0，应使用下一个空闲槽 slot2。
        var c = rig.Xbox("Xbox C");
        WaitForHotplugScan();
        sendsBefore = Sends().Length;
        rig.Tick(); // 移除仍失败；C 得到 slot2 并 Arrival
        var arrNew = Arrivals().Skip(arrBefore).ToArray();
        Check.Equal(1, arrNew.Length, "待移除失败期间新设备应得到其他空闲槽并 Arrival");
        Check.Equal(new ArrivalRecord(2, 0x7, TypeXbox, XboxSupportedButtons, XboxCaps), arrNew[0], "新设备应拿 slot2（mask 先保持 host 0x3 再加 bit4 = 0x7）");
        var nsC = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(0, nsC[0].Slot, "本帧仍然先重试 slot0 移除");
        Check.Equal(0x2, nsC[0].Mask, "仍为失败的移除 mask=0x2");
        Check.True(nsC.Any(x => x.Slot == 2 && x.Mask == 0x7), "新设备 slot2 的若干 Send 使用新 mask 0x7");

        // 恢复 Send：下一帧移除成功，mask 清位，slot0 释放。
        GamepadBridge.SendResult = 0;
        sendsBefore = Sends().Length;
        rig.Tick();
        ns = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(0, ns[0].Slot, "恢复后第一笔应是 slot0 的移除通知");
        CheckNeutral(ns[0], 0x6, "slot0 移除成功：从 hostMask 0x7 清位为 0x6，全零");
        Check.True(ns.Skip(1).All(x => x.Mask == 0x6), "移除成功后其余槽重发应使用新 mask 0x6");
        Check.Equal(2, ns.Skip(1).Select(x => x.Slot).Distinct().Count(), "其余两个槽都应同步新 mask");

        // 槽已释放：再接入新设备应复用 slot0，并带上“A 已移除、C 仍在 slot2”的 mask 0x7。
        var d = rig.Xbox("Xbox D");
        d.SetButton(Sdl.BTN_SOUTH, true);
        WaitForHotplugScan();
        int arrBefore2 = Arrivals().Length;
        sendsBefore = Sends().Length;
        rig.Tick();
        var arrD = Arrivals().Skip(arrBefore2).ToArray();
        Check.Equal(1, arrD.Length, "新设备 D 应 Arrival");
        Check.Equal(new ArrivalRecord(0, 0x7, TypeXbox, XboxSupportedButtons, XboxCaps), arrD[0], "移除成功后 slot0 可复用，mask 0x6|1=0x7");
        var nsD = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.True(nsD.Any(x => x.Slot == 0 && x.Mask == 0x7 && x.Buttons == FlagA), "D 在 slot0 的首帧状态应包含已按下的 A");
        Check.True(nsD.Any(x => x.Slot == 2 && x.Mask == 0x7), "C 在 slot2 重发使用新 mask 0x7");
    }

    private static void ReconnectReusesSlotAndReReportsState()
    {
        using var rig = new Rig();
        var xb = rig.Xbox("Xbox 一代");
        var ps = rig.Ps5();
        Check.Equal(0x3, rig.Prepare(), "Prepare=0x3");
        rig.Tick();

        xb.SetButton(Sdl.BTN_SOUTH, true);
        rig.Tick();
        Check.Equal(FlagA, LastSend(0).Buttons, "断开前 slot0 按住 A");

        // 拔出 slot0
        int sendsBefore = Sends().Length;
        int arrBefore = Arrivals().Length;
        xb.Detach();
        rig.Tick();
        var rm = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, rm.Length, "拔出 slot0 后：一次移除通知 + slot1 同步新 mask");
        Check.Equal(0, rm[0].Slot, "移除通知属 slot0");
        CheckNeutral(rm[0], 0x2, "slot0 移除通知 mask=0x2");
        Check.Equal(1, rm[1].Slot, "slot1 状态同步新 mask");
        Check.Equal(0x2, rm[1].Mask, "slot1 重发使用 mask=0x2");
        Check.Equal(0, rm[1].Buttons, "slot1 状态仍为中立");
        Check.Equal(arrBefore, Arrivals().Length, "拔出不产生 Arrival");

        // 重连（新的 SDL 实例，相同槽 0）：重报 Arrival 并立即带上当前状态。
        var xb2 = rig.Xbox("Xbox 二代");
        xb2.SetButton(Sdl.BTN_NORTH, true);
        xb2.SetAxis(Sdl.AXIS_RIGHTX, 7777);
        WaitForHotplugScan();
        sendsBefore = Sends().Length;
        rig.Tick();
        var arr = Arrivals().Skip(arrBefore).ToArray();
        Check.Equal(1, arr.Length, "重连后应重新 Arrival 一次");
        Check.Equal(new ArrivalRecord(0, 0x3, TypeXbox, XboxSupportedButtons, XboxCaps), arr[0], "重连复用 slot0，Arrival mask 0x2|1=0x3");
        var re = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, re.Length, "重连后应重报两槽状态");
        Check.Equal(0, re[0].Slot, "重连帧第一个 Send 属 slot0");
        Check.Equal((FlagY, 7777, 0x3), (re[0].Buttons, re[0].Rx, re[0].Mask), "重连设备首帧即包含按下的 Y 与 RX=7777（全量，不丢首帧输入）");
        Check.Equal(1, re[1].Slot, "重连帧第二个 Send 属 slot1");
        Check.Equal((0, 0x3), (re[1].Buttons, re[1].Mask), "slot1 因 mask 变化重发当前中立状态");

        // 重连后输入持续正常。
        sendsBefore = Sends().Length;
        xb2.SetAxis(Sdl.AXIS_RIGHTX, -7777);
        rig.Tick();
        var later = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, later.Length, "重连后仅变化的 slot0 发送");
        Check.Equal((FlagY, -7777, 0x3), (later[0].Buttons, later[0].Rx, later[0].Mask), "重连后 slot0 持续上报");
    }

    private static void StableMultiSlotNoRenumber()
    {
        using var rig = new Rig();
        var a = rig.Xbox("Xbox A");
        var b = rig.Ps5("DualSense B");
        var c = rig.Xbox("Xbox C");
        Check.Equal(0x7, rig.Prepare(), "三设备 Prepare=0x7");
        rig.Tick();
        var arr0 = Arrivals();
        Check.Equal(3, arr0.Length, "三设备首帧 Arrival");
        Check.Equal((0, 0x1, TypeXbox), (arr0[0].Slot, arr0[0].Mask, arr0[0].Type), "A→slot0 mask 0x1 Xbox");
        Check.Equal((1, 0x3, TypePs), (arr0[1].Slot, arr0[1].Mask, arr0[1].Type), "B→slot1 mask 0x3 PS");
        Check.Equal((2, 0x7, TypeXbox), (arr0[2].Slot, arr0[2].Mask, arr0[2].Type), "C→slot2 mask 0x7 Xbox");

        a.SetButton(Sdl.BTN_SOUTH, true);
        c.SetButton(Sdl.BTN_NORTH, true);
        rig.Tick();
        Check.Equal(FlagA, LastSend(0).Buttons, "A 在 slot0");
        Check.Equal(FlagY, LastSend(2).Buttons, "C 在 slot2");

        // 拔出中间的 B：A 仍 slot0、C 仍 slot2，不重排。
        int sendsBefore = Sends().Length;
        int arrBefore = Arrivals().Length;
        b.Detach();
        rig.Tick();
        var rm = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(3, rm.Length, "B 拔出后：移除通知 + 两个剩余槽同步 mask");
        Check.Equal(1, rm[0].Slot, "移除通知属 slot1");
        CheckNeutral(rm[0], 0x5, "slot1 移除通知 mask 从 0x7 清位为 0x5");
        Check.Equal(0, rm[1].Slot, "剩余 A 仍 slot0（不重排）");
        Check.Equal(FlagA, rm[1].Buttons, "A 的按下状态保持");
        Check.Equal(0x5, rm[1].Mask, "A 使用新 mask 0x5");
        Check.Equal(2, rm[2].Slot, "剩余 C 仍 slot2（不重排）");
        Check.Equal(FlagY, rm[2].Buttons, "C 的按下状态保持");
        Check.Equal(0x5, rm[2].Mask, "C 使用新 mask 0x5");
        Check.Equal(arrBefore, Arrivals().Length, "拔出不产生 Arrival");

        // 新设备 D 取最小空闲槽 slot1，不挤动 A/C。
        var d = rig.Xbox("Xbox D");
        WaitForHotplugScan();
        sendsBefore = Sends().Length;
        rig.Tick();
        var arrD = Arrivals().Skip(arrBefore).ToArray();
        Check.Equal(1, arrD.Length, "D 接入应 Arrival");
        Check.Equal((1, 0x7, TypeXbox), (arrD[0].Slot, arrD[0].Mask, arrD[0].Type), "D 取最小空闲槽 slot1，mask 0x5|2=0x7");
        Check.True(GamepadBridge.Sends().Skip(sendsBefore).Any(x => x.Slot == 0 && x.Mask == 0x7 && x.Buttons == FlagA), "A 仍 slot0 且获知新 mask");
        Check.True(GamepadBridge.Sends().Skip(sendsBefore).Any(x => x.Slot == 2 && x.Mask == 0x7 && x.Buttons == FlagY), "C 仍 slot2 且获知新 mask");

        d.SetButton(Sdl.BTN_EAST, true);
        rig.Tick();
        Check.Equal(FlagB, LastSend(1).Buttons, "D 的输入从 slot1 上报");
        Check.Equal(FlagA, LastSend(0).Buttons, "A 的输入仍来自 slot0");
        Check.Equal(FlagY, LastSend(2).Buttons, "C 的输入仍来自 slot2");
    }

    private static void SlotFullIgnoresFifthThenAdmitsWhenFreed()
    {
        using var rig = new Rig();
        var d0 = rig.Xbox("Xbox 0");
        var d1 = rig.Ps5("DualSense 1");
        var d2 = rig.Xbox("Xbox 2");
        var d3 = rig.Ps5("DualSense 3");
        Check.Equal(0xF, rig.Prepare(), "四设备 Prepare=0xF");
        rig.Tick();
        var arr0 = Arrivals();
        Check.Equal(4, arr0.Length, "四设备首帧 Arrival");
        Check.Equal((0, 0x1, TypeXbox), (arr0[0].Slot, arr0[0].Mask, arr0[0].Type), "d0→slot0 mask 0x1");
        Check.Equal((1, 0x3, TypePs), (arr0[1].Slot, arr0[1].Mask, arr0[1].Type), "d1→slot1 mask 0x3");
        Check.Equal((2, 0x7, TypeXbox), (arr0[2].Slot, arr0[2].Mask, arr0[2].Type), "d2→slot2 mask 0x7");
        Check.Equal((3, 0xF, TypePs), (arr0[3].Slot, arr0[3].Mask, arr0[3].Type), "d3→slot3 mask 0xF");
        var s0 = Sends();
        Check.Equal(4, s0.Length, "四槽首帧各一次 Send");
        foreach (var s in s0) CheckNeutral(s, 0xF, $"四槽首帧 slot{s.Slot}");
        Check.SequenceEqual(new[] { 0, 1, 2, 3 }, s0.Select(x => x.Slot), "首帧 Send 槽顺序");

        // 第 5 个设备：槽满忽略，不占用、不上报、不发送。
        var fifth = rig.Xbox("Xbox 第五个");
        fifth.SetButton(Sdl.BTN_SOUTH, true);
        WaitForHotplugScan();
        int sendsBefore = Sends().Length;
        int arrBefore = Arrivals().Length;
        rig.Tick();
        rig.Tick();
        Check.Equal(arrBefore, Arrivals().Length, "槽满时第 5 个设备不应 Arrival");
        Check.Equal(sendsBefore, Sends().Length, "槽满时第 5 个设备的输入不应产生 Send（已有槽状态未变也不重发）");
        Check.Equal(0xF, LastSend(3).Mask, "现有槽 mask 仍为 0xF");

        // 拔出 slot1 的 d1：移除通知清位，其余槽同步 mask=0xD。
        d1.Detach();
        rig.Tick();
        var rm = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, rm[0].Slot, "移除通知属 slot1");
        CheckNeutral(rm[0], 0xD, "slot1 移除通知 mask=0xD 全零");
        foreach (int slot in new[] { 0, 2, 3 })
            Check.True(rm.Any(x => x.Slot == slot && x.Mask == 0xD), $"slot{slot} 应同步新 mask 0xD");
        Check.Equal(arrBefore, Arrivals().Length, "slot1 移除帧不应马上把第 5 个设备塞进来");

        // 下一次枚举（节流窗口 ~200ms 后）的第 5 个设备自动占用空出的最小槽 slot1，Arrival 并携带当前按住状态（A）。
        WaitForHotplugScan();
        sendsBefore = Sends().Length;
        rig.Tick();
        var arr5 = Arrivals().Skip(arrBefore).ToArray();
        Check.Equal(1, arr5.Length, "空出槽后第 5 个设备应自动 Arrival");
        Check.Equal((1, 0xF, TypeXbox), (arr5[0].Slot, arr5[0].Mask, arr5[0].Type), "第 5 个设备取 slot1，Arrival mask 0xD|2=0xF");
        var ns5 = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.True(ns5.Any(x => x.Slot == 1 && x.Mask == 0xF && x.Buttons == FlagA), "第 5 个设备首帧状态包含此前按住的 A");
        Check.Equal(0xF, LastSend(0).Mask, "d0 继续使用 slot0 与新 mask 0xF");
        Check.Equal(0xF, LastSend(2).Mask, "d2 继续使用 slot2 与新 mask 0xF");
        Check.Equal(0xF, LastSend(3).Mask, "d3 继续使用 slot3 与新 mask 0xF");
    }

    private static void SlotIsolation()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();
        xb.ResetRumbleLog();
        ps.ResetRumbleLog();

        // 只有 Xbox 的输入：只有 slot0 发送。
        int sendsBefore = Sends().Length;
        int touchBefore = Touches().Length;
        xb.SetButton(Sdl.BTN_SOUTH, true);
        rig.Tick();
        var s = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, s.Length, "Xbox 按键只应发送 slot0");
        Check.Equal((0, 0x3, FlagA), (s[0].Slot, s[0].Mask, s[0].Buttons), "slot0 状态（mask 0x3 同时含 slot1）");
        Check.Equal(touchBefore, Touches().Length, "Xbox 输入不产生 Touch");

        // 只有 PS5 的按钮+触摸：只有 slot1 发送，Touch 只带 slot1。
        sendsBefore = Sends().Length;
        ps.SetButton(Sdl.BTN_TOUCHPAD, true);
        ps.SetTouchpad(0, true, 0.5f, 0.6f, 0.7f);
        rig.Tick();
        s = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, s.Length, "PS5 输入只应发送 slot1");
        Check.Equal((1, 0x3, FlagTouchpad), (s[0].Slot, s[0].Mask, s[0].Buttons), "slot1 状态（不含 slot0 的 A）");
        var t = GamepadBridge.Touches().Skip(touchBefore).ToArray();
        Check.Equal(1, t.Length, "触摸只产生一个事件");
        Check.Equal((1, TouchDown, 0), (t[0].Slot, t[0].Kind, t[0].Finger), "触摸事件属 slot1");
        Check.Near(0.5f, t[0].X, 1e-4f, "slot1 触摸 x");

        // Xbox 轴变化只影响 slot0。
        sendsBefore = Sends().Length;
        xb.SetAxis(Sdl.AXIS_LEFTX, -22222);
        rig.Tick();
        s = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, s.Length, "Xbox 轴变化只发送 slot0");
        Check.Equal((0, -22222, FlagA, 0x3), (s[0].Slot, s[0].Lx, s[0].Buttons, s[0].Mask), "slot0 轴更新且保留自己的 A");

        // 反馈按槽隔离。
        GamepadBridge.EnqueueFeedback(0, 111, 222, 333, 444);
        rig.Tick();
        Check.Equal((111, 222), (LowOf(xb), HighOf(xb)), "slot0 反馈到 Xbox");
        Check.Equal((333, 444), (LeftOf(xb), RightOf(xb)), "slot0 扳机反馈到 Xbox");
        Check.Equal(0, ps.RumbleCount, "slot0 反馈不应震动 PS5");
        Check.Equal(0, ps.TriggerRumbleCount, "slot0 扳机反馈不应震动 PS5");

        GamepadBridge.EnqueueFeedback(1, 555, 666, 777, 888);
        rig.Tick();
        Check.Equal((555, 666), (LowOf(ps), HighOf(ps)), "slot1 反馈到 PS5");
        Check.Equal((777, 888), (LeftOf(ps), RightOf(ps)), "slot1 扳机反馈到 PS5");
        Check.Equal((111, 222), (LowOf(xb), HighOf(xb)), "slot1 反馈不影响 Xbox");
        Check.Equal(1, xb.RumbleCount, "slot0 Rumble 仍只有 1 次");

        // 拔出 Xbox：PS5 的触摸/按键/反馈继续正常，slot1 使用 mask 0x2。
        sendsBefore = Sends().Length;
        touchBefore = Touches().Length;
        xb.Detach();
        rig.Tick();
        Check.Equal(0, GamepadBridge.Sends().Skip(sendsBefore).First().Slot, "先发送 slot0 移除通知");
        CheckNeutral(GamepadBridge.Sends().Skip(sendsBefore).First(), 0x2, "slot0 移除通知 mask=0x2");
        Check.Equal(0x2, LastSend(1).Mask, "slot1 重发使用 mask=0x2");
        Check.Equal(FlagTouchpad, LastSend(1).Buttons, "slot1 状态不受 slot0 拔出影响");

        ps.SetTouchpad(0, true, 0.55f, 0.65f, 0.75f);
        ps.SetButton(Sdl.BTN_EAST, true);
        rig.Tick();
        var t2 = GamepadBridge.Touches().Skip(touchBefore).ToArray();
        Check.Equal(1, t2.Length, "slot0 拔出后 slot1 的触摸仍正常");
        Check.Equal((1, TouchMove, 0), (t2[0].Slot, t2[0].Kind, t2[0].Finger), "slot1 触摸 MOVE");
        Check.Equal((FlagTouchpad | FlagB, 0x2), (LastSend(1).Buttons, LastSend(1).Mask), "slot1 按键继续上报（B 加入）");

        GamepadBridge.EnqueueFeedback(1, 999, 1000, 1100, 1200);
        rig.Tick();
        Check.Equal((999, 1000), (LowOf(ps), HighOf(ps)), "slot0 拔出后 slot1 反馈仍到达 PS5");
        Check.Equal((1100, 1200), (LeftOf(ps), RightOf(ps)), "slot1 扳机反馈仍到达 PS5");
    }
}
