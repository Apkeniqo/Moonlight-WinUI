using MoonlightWinUI;

namespace GamepadTests;

/// <summary>健壮性边界：构造/日志委托异常、Dispose 幂等、Prepare 重枚举与重报。</summary>
internal static partial class Tests
{
    private static void NullLogRejectedAndLoggingFailureIsolated()
    {
        bool threw = false;
        try { _ = new GamepadInput(null!); }
        catch (ArgumentNullException) { threw = true; }
        Check.True(threw, "GamepadInput(null) 应抛 ArgumentNullException");

        SdlSession.EnsureInitialized();
        using var xb = VirtualGamepad.Attach("Xbox Wireless Controller", 0x045e, 0x0b12, nfingers: 0);
        // 日志委托每次都抛异常：串流输入仍必须工作，异常不得冒出 Tick/Prepare/Dispose。
        var input = new GamepadInput(_ => throw new InvalidOperationException("日志委托故意抛异常"), true, true);
        try
        {
            Check.Equal(0x1, input.Prepare(), "日志异常不影响 Prepare 返回位图");
            input.Tick(true);
            Check.Equal(1, Arrivals().Length, "日志异常不影响 Arrival");
            xb.SetButton(Sdl.BTN_SOUTH, true);
            input.Tick(true);
            Check.Equal(FlagA, LastSend(0).Buttons, "日志异常不影响输入上报");
            GamepadBridge.EnqueueFeedback(0, 10, 20, 30, 40);
            input.Tick(true);
            Check.Equal((10, 20), (LowOf(xb), HighOf(xb)), "日志异常不影响震动");
            input.Tick(false);
            Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "日志异常不影响失焦停震");
        }
        finally
        {
            input.Dispose(); // 日志异常也不应从 Dispose 冒出
        }
    }

    private static void DisposeIsIdempotentAndSafe()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();
        xb.SetButton(Sdl.BTN_SOUTH, true);
        rig.Tick();
        xb.ResetRumbleLog();
        GamepadBridge.EnqueueFeedback(0, 300, 400, 500, 600);
        rig.Tick();
        Check.Equal((300, 400), (LowOf(xb), HighOf(xb)), "Dispose 前震动已施加");

        int sendsBefore = Sends().Length;
        int arrBefore = Arrivals().Length;
        rig.Input.Dispose();

        // Dispose 走 Suspend：停震 + 撤销注册（连接中）。
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "Dispose 应停震普通马达");
        Check.Equal((0, 0), (LeftOf(xb), RightOf(xb)), "Dispose 应停震扳机马达");
        var unreg = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(1, unreg.Length, "Dispose 应为已注册槽发送一次撤销事件");
        CheckNeutral(unreg[0], 0x0, "Dispose 撤销注册（mask 0x1 清位为 0）");

        int sendsAfter = Sends().Length;
        int rumbleAfter = xb.RumbleCount;
        // 二次 Dispose 与 Dispose 后调用必须安全且无副作用。
        rig.Input.Dispose();
        rig.Input.Tick(true);
        rig.Input.Tick(false);
        rig.Input.Suspend();
        Check.Equal(0, rig.Input.Prepare(), "Dispose 后 Prepare 应返回 0");
        Check.Equal(sendsAfter, Sends().Length, "Dispose 后 Tick/Prepare/Suspend 不应再发送");
        Check.Equal(arrBefore, Arrivals().Length, "Dispose 后不应再 Arrival");
        Check.Equal(rumbleAfter, xb.RumbleCount, "Dispose 后不应再触碰震动");

        // 测试端设备仍可安全分离。
        xb.Detach();
    }

    private static void PrepareAgainReEnumeratesAndReReports()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        Check.Equal(0x3, rig.Prepare(), "首次 Prepare=0x3");
        rig.Tick();

        xb.SetButton(Sdl.BTN_SOUTH, true);
        ps.SetTouchpad(0, true, 0.33f, 0.44f, 0.55f);
        rig.Tick();
        Check.Equal(FlagA, LastSend(0).Buttons, "Prepare 前 slot0 按住 A");
        var touchBefore = Touches();
        Check.Equal(1, touchBefore.Length, "Prepare 前应有一个触摸 DOWN");

        // 再次 Prepare：清空并重新打开 SDL 手柄，但不向主机发送任何事件。
        int arrBefore = Arrivals().Length;
        int sendsBefore = Sends().Length;
        int touchCountBefore = Touches().Length;
        int mask = rig.Prepare();
        Check.Equal(0x3, mask, "再次 Prepare 的初始活动位图应仍为 0x3");
        Check.Equal(arrBefore, Arrivals().Length, "Prepare 本身不应调用 Arrival");
        Check.Equal(sendsBefore, Sends().Length, "Prepare 本身不应调用 Send");
        Check.Equal(touchCountBefore, Touches().Length, "Prepare 本身不应调用 Touch");

        // 首个 Tick：全部重新 Arrival 并重报当前真实状态（按住 A、触摸仍按下→重新 DOWN）。
        sendsBefore = Sends().Length;
        rig.Tick();
        var arr = Arrivals().Skip(arrBefore).ToArray();
        Check.Equal(2, arr.Length, "Prepare 后首帧重新 Arrival 两槽");
        Check.Equal(new ArrivalRecord(0, 0x1, TypeXbox, XboxSupportedButtons, XboxCaps), arr[0], "Prepare 后 slot0 Arrival 重报");
        Check.Equal(new ArrivalRecord(1, 0x3, TypePs, Ps5SupportedButtons, Ps5Caps), arr[1], "Prepare 后 slot1 Arrival 重报");
        var re = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, re.Length, "Prepare 后首帧重报两槽状态");
        Check.Equal((FlagA, 0x3), (re[0].Buttons, re[0].Mask), "Prepare 后 slot0 当前状态含已按下的 A");
        Check.Equal((0, 0x3), (re[1].Buttons, re[1].Mask), "Prepare 后 slot1 状态重新从中立开始");
        var t = GamepadBridge.Touches().Skip(touchCountBefore).ToArray();
        Check.Equal(1, t.Length, "Prepare 后仍按下的手指重新发送 DOWN");
        Check.Equal((1, TouchDown, 0), (t[0].Slot, t[0].Kind, t[0].Finger), "Prepare 后触摸重新 DOWN 属 slot1");
        Check.Near(0.33f, t[0].X, 1e-4f, "Prepare 后重新 DOWN x");
    }
}
