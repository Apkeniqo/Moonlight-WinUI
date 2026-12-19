using MoonlightWinUI;

namespace GamepadTests;

/// <summary>主机反馈→物理震动（双马达 + 扳机马达）、停震、失焦中立、Suspend 与串流断开/重连重报。</summary>
internal static partial class Tests
{
    private static int LowOf(VirtualGamepad d) => d.LastRumble.Low;
    private static int HighOf(VirtualGamepad d) => d.LastRumble.High;
    private static int LeftOf(VirtualGamepad d) => d.LastTriggerRumble.Left;
    private static int RightOf(VirtualGamepad d) => d.LastTriggerRumble.Right;

    private static void FeedbackAppliedToOwnDeviceAndNoRepeat()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();
        xb.ResetRumbleLog();
        ps.ResetRumbleLog();

        GamepadBridge.EnqueueFeedback(0, 1000, 2000, 3000, 4000);
        GamepadBridge.EnqueueFeedback(1, 500, 600, 700, 800);
        rig.Tick();

        Check.Equal((1000, 2000), (LowOf(xb), HighOf(xb)), "slot0 普通马达 low/high 应写到 Xbox（slot0）");
        Check.Equal((3000, 4000), (LeftOf(xb), RightOf(xb)), "slot0 扳机马达 left/right 应写到 Xbox");
        Check.Equal((500, 600), (LowOf(ps), HighOf(ps)), "slot1 普通马达应写到 PS5（slot1）");
        Check.Equal((700, 800), (LeftOf(ps), RightOf(ps)), "slot1 扳机马达应写到 PS5");
        Check.Equal(1, xb.RumbleCount, "Xbox 本次反馈只调用一次 Rumble");
        Check.Equal(1, xb.TriggerRumbleCount, "Xbox 本次反馈只调用一次 RumbleTriggers");
        Check.Equal(1, ps.RumbleCount, "PS5 本次反馈只调用一次 Rumble");
        Check.Equal(1, ps.TriggerRumbleCount, "PS5 本次反馈只调用一次 RumbleTriggers");

        // 没有新反馈且未到刷新周期：不重复调用。
        rig.Tick();
        rig.Tick();
        Check.Equal(1, xb.RumbleCount, "无新反馈时不应重复 Rumble");
        Check.Equal(1, xb.TriggerRumbleCount, "无新反馈时不应重复 RumbleTriggers");
        Check.Equal(1, ps.RumbleCount, "PS5 无新反馈时不应重复 Rumble");
        Check.Equal(1, ps.TriggerRumbleCount, "PS5 无新反馈时不应重复 RumbleTriggers");

        // 仅更新一槽：只有该槽重发。
        GamepadBridge.EnqueueFeedback(1, 9000, 8000, 7000, 6000);
        rig.Tick();
        Check.Equal(1, xb.RumbleCount, "slot1 更新不应波及 slot0");
        Check.Equal(2, ps.RumbleCount, "slot1 更新应立即重发 Rumble");
        Check.Equal((9000, 8000), (LowOf(ps), HighOf(ps)), "slot1 新普通马达值");
        Check.Equal((7000, 6000), (LeftOf(ps), RightOf(ps)), "slot1 新扳机马达值");
    }

    private static void FeedbackSameValueAndContinuousKeepAlive()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();
        xb.ResetRumbleLog();

        // 首次反馈（全非零）：SDL 效果时长 1000ms。
        GamepadBridge.EnqueueFeedback(0, 1111, 2222, 3333, 4444);
        rig.Tick();
        Check.Equal((1111, 2222), (LowOf(xb), HighOf(xb)), "首次反馈普通马达");
        Check.Equal((3333, 4444), (LeftOf(xb), RightOf(xb)), "首次反馈扳机马达");

        // 1) 主机在到期前再次下发完全相同的值：应立即调用续期。
        // SDL 对“相同强度”只更新到期时间、不保证再触发驱动回调（SDL_joystick.c 的 rumble 重发逻辑），
        // 因此这里不数回调次数，而是过了原始 1s 到期点后读设备状态是否仍为非零。
        Thread.Sleep(650);
        rig.Tick();
        GamepadBridge.EnqueueFeedback(0, 1111, 2222, 3333, 4444);
        rig.Tick();          // ≈650ms 处续期，新到期点 ≈1650ms
        Thread.Sleep(500);   // ≈1150ms，已超过原始 1000ms 到期点
        rig.Tick();
        Check.Equal((1111, 2222), (LowOf(xb), HighOf(xb)), "同值反馈更新应立即续期：超过原 1s 到期点后普通马达仍保持非零");
        Check.Equal((3333, 4444), (LeftOf(xb), RightOf(xb)), "同值反馈更新应立即续期：超过原 1s 到期点后扳机马达仍保持非零");

        // 2) 持续非零且主机不再更新：约 1.25s、每 50ms 驱动一次生产 Tick（与 UI 定时器节奏近似），
        // 生产必须周期性续期（1000ms 时长 / 500ms 刷新），不得在 1s 到期时被 SDL 自动归零。
        long until = Environment.TickCount64 + 1250;
        while (Environment.TickCount64 < until)
        {
            rig.Tick();
            Thread.Sleep(50);
        }
        rig.Tick();
        Check.Equal((1111, 2222), (LowOf(xb), HighOf(xb)), "持续非零驱动 1.25s：普通马达不应提前归零");
        Check.Equal((3333, 4444), (LeftOf(xb), RightOf(xb)), "持续非零驱动 1.25s：扳机马达不应提前归零");
    }

    private static void FeedbackZeroStopsAndValuesClamped()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();
        xb.ResetRumbleLog();

        // 越界反馈被 clamp 到 0..65535 后转 ushort。
        GamepadBridge.EnqueueFeedback(0, -5, 70000, 70000, -1);
        rig.Tick();
        Check.Equal(1, xb.RumbleCount, "越界反馈仍应下发");
        Check.Equal((0, 65535), (LowOf(xb), HighOf(xb)), "普通马达应 clamp 到 0..65535");
        Check.Equal((65535, 0), (LeftOf(xb), RightOf(xb)), "扳机马达应 clamp 到 0..65535");

        // 反馈全零 = 停震：两路都用 0 下发一次。
        xb.ResetRumbleLog();
        GamepadBridge.EnqueueFeedback(0, 0, 0, 0, 0);
        rig.Tick();
        Check.Equal(1, xb.RumbleCount, "归零反馈应调用一次 Rumble(0,0)");
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "归零反馈停震 Rumble=(0,0)");
        Check.Equal(1, xb.TriggerRumbleCount, "归零反馈应调用一次 RumbleTriggers(0,0)");
        Check.Equal((0, 0), (LeftOf(xb), RightOf(xb)), "归零反馈停震 RumbleTriggers=(0,0)");

        // 已停震后不再重复发零。
        rig.Tick();
        rig.Tick();
        Check.Equal(1, xb.RumbleCount, "停震后无新反馈不应重复发零");
        Check.Equal(1, xb.TriggerRumbleCount, "停震后无新反馈不应重复发零（扳机）");

        // 只有扳机马达非零（普通马达目标为 0，且物理上已经是 0）：
        // SDL 对“相同强度”不触发驱动回调（包括 0→0），所以这里只断言扳机回调与普通马达保持 0。
        xb.ResetRumbleLog();
        GamepadBridge.EnqueueFeedback(0, 0, 0, 1200, 3400);
        rig.Tick();
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "普通马达保持 0（不残留旧的非零强度）");
        Check.True(xb.RumbleHistory.All(r => r.Low == 0 && r.High == 0), "普通马达历史上从未被下发非零值");
        Check.Equal(1, xb.TriggerRumbleCount, "扳机马达应下发");
        Check.Equal((1200, 3400), (LeftOf(xb), RightOf(xb)), "扳机马达值");

        // 接着全部归零停震：扳机从非零变为 0 → 必然回调；普通马达 0→0 不回拨。
        xb.ResetRumbleLog();
        GamepadBridge.EnqueueFeedback(0, 0, 0, 0, 0);
        rig.Tick();
        Check.Equal(1, xb.TriggerRumbleCount, "仅扳机震动后归零：扳机马达应收到一次 (0,0)");
        Check.Equal((0, 0), (LeftOf(xb), RightOf(xb)), "仅扳机震动后归零：扳机马达归零");
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "普通马达仍为 0");
        Check.True(xb.RumbleHistory.All(r => r.Low == 0 && r.High == 0), "普通马达全程保持 0");
    }

    private static void FocusLossStopsRumbleCachesAndRestoresLatest()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();
        xb.ResetRumbleLog();

        GamepadBridge.EnqueueFeedback(0, 100, 200, 300, 400);
        rig.Tick();
        Check.Equal((100, 200), (LowOf(xb), HighOf(xb)), "失焦前震动已施加");
        Check.Equal(1, xb.RumbleCount, "失焦前 Rumble 次数");
        Check.Equal(1, xb.TriggerRumbleCount, "失焦前 RumbleTriggers 次数");

        // 失焦：立即以 0 停震。
        rig.Tick(false);
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "失焦应立即 Rumble(0,0) 停震");
        Check.Equal((0, 0), (LeftOf(xb), RightOf(xb)), "失焦应立即 RumbleTriggers(0,0) 停震");
        Check.Equal(2, xb.RumbleCount, "失焦停震 Rumble 次数");
        Check.Equal(2, xb.TriggerRumbleCount, "失焦停震 RumbleTriggers 次数");

        // 持续失焦不重复停震。
        rig.Tick(false);
        rig.Tick(false);
        Check.Equal(2, xb.RumbleCount, "持续失焦不应重复停震");
        Check.Equal(2, xb.TriggerRumbleCount, "持续失焦不应重复停震（扳机）");

        // 失焦期间主机持续更新反馈：只缓存最新目标，不施加到设备。
        GamepadBridge.EnqueueFeedback(0, 500, 600, 700, 800);
        rig.Tick(false);
        Check.Equal(2, xb.RumbleCount, "失焦期间收到反馈不应施加 Rumble");
        Check.Equal(2, xb.TriggerRumbleCount, "失焦期间收到反馈不应施加 RumbleTriggers");
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "失焦期间物理马达保持停止");
        GamepadBridge.EnqueueFeedback(0, 1500, 1600, 1700, 1800);
        rig.Tick(false);
        rig.Tick(false);
        Check.Equal(2, xb.RumbleCount, "失焦期间多次反馈仍不施加");
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "失焦期间物理马达仍停止");

        // 重聚焦：恢复的是失焦期间缓存的“最新”目标，不是失焦前的旧值。
        rig.Tick(true);
        Check.Equal(3, xb.RumbleCount, "重聚焦应恢复 Rumble（一次）");
        Check.Equal((1500, 1600), (LowOf(xb), HighOf(xb)), "重聚焦应恢复最新普通马达目标");
        Check.Equal(3, xb.TriggerRumbleCount, "重聚焦应恢复 RumbleTriggers（一次）");
        Check.Equal((1700, 1800), (LeftOf(xb), RightOf(xb)), "重聚焦应恢复最新扳机马达目标");

        // 恢复后稳定不重复。
        rig.Tick();
        Check.Equal(3, xb.RumbleCount, "重聚焦恢复后下一帧不应重复");
        Check.Equal(3, xb.TriggerRumbleCount, "重聚焦恢复后下一帧不应重复（扳机）");
    }

    private static void FocusLossNeutralInputsAndRefocusRestores()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        // 两个设备都处于非中立状态：按键、摇杆、扳机、触摸同时生效。
        xb.SetButton(Sdl.BTN_SOUTH, true);
        xb.SetAxis(Sdl.AXIS_LEFTX, 12345);
        xb.SetAxis(Sdl.AXIS_LEFTY, -20000);
        xb.SetAxis(Sdl.AXIS_RIGHTY, -20000);
        InjectTrigger(xb, Sdl.AXIS_LEFT_TRIGGER, short.MaxValue);
        ps.SetButton(Sdl.BTN_TOUCHPAD, true);
        ps.SetButton(Sdl.BTN_EAST, true);
        ps.SetAxis(Sdl.AXIS_RIGHTX, -7777);
        ps.SetTouchpad(0, true, 0.4f, 0.6f, 0.5f);
        rig.Tick();

        var pre = LastSend(0);
        Check.Equal(FlagA, pre.Buttons, "失焦前 slot0 buttons");
        Check.Equal(12345, pre.Lx, "失焦前 slot0 lx");
        Check.Equal(20000, pre.Ly, "失焦前 slot0 ly（raw -20000 取反）");
        Check.Equal(20000, pre.Ry, "失焦前 slot0 ry（RIGHTY raw -20000 取反为 +20000）");
        Check.Equal(255, pre.Lt, "失焦前 slot0 lt 满值");
        var pps = LastSend(1);
        Check.Equal(FlagTouchpad | FlagB, pps.Buttons, "失焦前 slot1 buttons（PS5 TOUCHPAD+B）");
        Check.Equal(-7777, pps.Rx, "失焦前 slot1 rx");

        int arrivalsBefore = Arrivals().Length;
        int sendsBefore = Sends().Length;
        rig.Tick(false);

        // 失焦：所有已注册槽立即发送中立状态（按键/扳机/摇杆全 0），mask 不变，不撤销 Arrival。
        var neutral = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, neutral.Length, "失焦首帧应为两个槽各发送一次中立状态");
        Check.Equal(0, neutral[0].Slot, "失焦中立第一个 Send 属 slot0");
        CheckNeutral(neutral[0], 0x3, "失焦中立 slot0");
        Check.Equal(1, neutral[1].Slot, "失焦中立第二个 Send 属 slot1");
        CheckNeutral(neutral[1], 0x3, "失焦中立 slot1");
        Check.Equal(arrivalsBefore, Arrivals().Length, "失焦不应重复 Arrival 或撤销注册");

        // 持续失焦：不重复发中立；物理输入变化也不发送（仍保持已发送的中立状态）。
        sendsBefore = Sends().Length;
        rig.Tick(false);
        Check.Equal(sendsBefore, Sends().Length, "失焦持续期间不应重复发中立状态");
        xb.SetButton(Sdl.BTN_EAST, true);
        xb.SetAxis(Sdl.AXIS_LEFTX, -1000);
        rig.Tick(false);
        Check.Equal(sendsBefore, Sends().Length, "失焦期间物理输入变化不应发送（主机保持中立）");

        // 重聚焦：不重复 Arrival，立即重发两槽当前真实状态。
        sendsBefore = Sends().Length;
        rig.Tick(true);
        var restored = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, restored.Length, "重聚焦应重发两个槽的真实状态");
        Check.Equal(0, restored[0].Slot, "重聚焦第一个 Send 属 slot0");
        Check.Equal(FlagA | FlagB, restored[0].Buttons, "重聚焦 slot0 buttons 恢复（A+B）");
        Check.Equal(-1000, restored[0].Lx, "重聚焦 slot0 lx 恢复当前值");
        Check.Equal(20000, restored[0].Ly, "重聚焦 slot0 ly 仍为取反后的 20000");
        Check.Equal(255, restored[0].Lt, "重聚焦 slot0 lt 恢复");
        Check.Equal(0x3, restored[0].Mask, "重聚焦 slot0 mask");
        Check.Equal(1, restored[1].Slot, "重聚焦第二个 Send 属 slot1");
        Check.Equal(FlagTouchpad | FlagB, restored[1].Buttons, "重聚焦 slot1 buttons 恢复");
        Check.Equal(-7777, restored[1].Rx, "重聚焦 slot1 rx 恢复");
        Check.Equal(0x3, restored[1].Mask, "重聚焦 slot1 mask");
        Check.Equal(arrivalsBefore, Arrivals().Length, "重聚焦不应重复 Arrival");

        // 重聚焦后稳定不再重发。
        sendsBefore = Sends().Length;
        rig.Tick(true);
        Check.Equal(sendsBefore, Sends().Length, "重聚焦恢复后状态不变不应重发");
    }

    private static void SuspendStopsUnregistersAndReReports()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        xb.SetButton(Sdl.BTN_SOUTH, true);
        ps.SetButton(Sdl.BTN_EAST, true);
        rig.Tick();
        xb.ResetRumbleLog();
        ps.ResetRumbleLog();
        GamepadBridge.EnqueueFeedback(0, 200, 300, 400, 500);
        GamepadBridge.EnqueueFeedback(1, 600, 700, 800, 900);
        rig.Tick();
        Check.Equal((200, 300), (LowOf(xb), HighOf(xb)), "Suspend 前 slot0 震动已施加");
        Check.Equal((600, 700), (LowOf(ps), HighOf(ps)), "Suspend 前 slot1 震动已施加");

        int sendsBefore = Sends().Length;
        int arrivalsBefore = Arrivals().Length;
        rig.Suspend();

        // Suspend 先停震（0 值调用）。
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "Suspend 应停震 Xbox 普通马达");
        Check.Equal((0, 0), (LeftOf(xb), RightOf(xb)), "Suspend 应停震 Xbox 扳机马达");
        Check.Equal((0, 0), (LowOf(ps), HighOf(ps)), "Suspend 应停震 PS5 普通马达");
        Check.Equal((0, 0), (LeftOf(ps), RightOf(ps)), "Suspend 应停震 PS5 扳机马达");

        // 再逐槽撤销注册：mask 依次清位，controllerNumber=该槽，全部状态为零。
        var unreg = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, unreg.Length, "Suspend 应为两个已注册槽各发一次撤销事件");
        Check.Equal(0, unreg[0].Slot, "撤销第一个应是 slot0");
        CheckNeutral(unreg[0], 0x2, "Suspend 撤销 slot0（从 0x3 清位到 0x2）");
        Check.Equal(1, unreg[1].Slot, "撤销第二个应是 slot1");
        CheckNeutral(unreg[1], 0x0, "Suspend 撤销 slot1（从 0x2 清位到 0x0）");
        Check.Equal(arrivalsBefore, Arrivals().Length, "Suspend 不调用 Arrival");

        // 挂起后再次 Tick：设备重新打开，全部重新 Arrival 并发送当前真实状态（之前按住的键仍有效）。
        sendsBefore = Sends().Length;
        arrivalsBefore = Arrivals().Length;
        xb.ResetRumbleLog();
        ps.ResetRumbleLog();
        rig.Tick();
        var arr = Arrivals().Skip(arrivalsBefore).ToArray();
        Check.Equal(2, arr.Length, "Suspend 后首次 Tick 应重新 Arrival 两槽");
        Check.Equal(new ArrivalRecord(0, 0x1, TypeXbox, XboxSupportedButtons, XboxCaps), arr[0], "Suspend 后 slot0 重报 Arrival");
        Check.Equal(new ArrivalRecord(1, 0x3, TypePs, Ps5SupportedButtons, Ps5Caps), arr[1], "Suspend 后 slot1 重报 Arrival");
        var re = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, re.Length, "Suspend 后重报应各槽发送当前状态");
        Check.Equal((FlagA, 0x3), (re[0].Buttons, re[0].Mask), "Suspend 后 slot0 状态重报（A 仍按下）");
        Check.Equal((FlagB, 0x3), (re[1].Buttons, re[1].Mask), "Suspend 后 slot1 状态重报（B 仍按下）");

        // 撤销时若连接已断（IsConnected=false）：不发送撤销，但仍停震并清空；重连后重报。
        GamepadBridge.IsConnected = false;
        xb.ResetRumbleLog();
        GamepadBridge.EnqueueFeedback(0, 0, 0, 0, 0); // 与基线无关
        sendsBefore = Sends().Length;
        rig.Suspend();
        Check.Equal(sendsBefore, Sends().Length, "未连接时 Suspend 不应发送撤销事件");
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "未连接时 Suspend 仍应停震（可能已为 0）");
    }

    private static void DisconnectedStopsClearsAndReconnectReReports()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        // 让两个设备都有非中立状态且震动已施加。
        xb.SetButton(Sdl.BTN_SOUTH, true);
        ps.SetButton(Sdl.BTN_EAST, true);
        ps.SetTouchpad(0, true, 0.45f, 0.55f, 0.65f);
        rig.Tick();
        xb.ResetRumbleLog();
        ps.ResetRumbleLog();
        GamepadBridge.EnqueueFeedback(0, 900, 800, 700, 600);
        GamepadBridge.EnqueueFeedback(1, 400, 300, 200, 100);
        rig.Tick();
        Check.Equal((900, 800), (LowOf(xb), HighOf(xb)), "断开前 slot0 震动");
        Check.Equal((400, 300), (LowOf(ps), HighOf(ps)), "断开前 slot1 震动");
        int xbRumblesBefore = xb.RumbleCount, psRumblesBefore = ps.RumbleCount;

        // 串流未就绪：不发送、停震、清本地注册与缓存。
        GamepadBridge.IsConnected = false;
        int sendsBefore = Sends().Length;
        int arrivalsBefore = Arrivals().Length;
        int touchesBefore = Touches().Length;
        rig.Tick();
        Check.Equal(sendsBefore, Sends().Length, "IsConnected=false：Tick 不应 Send");
        Check.Equal(arrivalsBefore, Arrivals().Length, "IsConnected=false：Tick 不应 Arrival");
        Check.Equal(touchesBefore, Touches().Length, "IsConnected=false：Tick 不应 Touch");
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "IsConnected=false：应立即停震 Xbox 普通马达");
        Check.Equal((0, 0), (LeftOf(xb), RightOf(xb)), "IsConnected=false：应立即停震 Xbox 扳机马达");
        Check.Equal((0, 0), (LowOf(ps), HighOf(ps)), "IsConnected=false：应立即停震 PS5 普通马达");
        Check.Equal((0, 0), (LeftOf(ps), RightOf(ps)), "IsConnected=false：应立即停震 PS5 扳机马达");
        Check.True(xb.RumbleCount > xbRumblesBefore && ps.RumbleCount > psRumblesBefore, "停震应真实调用 SDL_RumbleJoystick");
        int xbAfterStop = xb.RumbleCount, psAfterStop = ps.RumbleCount;

        // 断开期间：物理输入变化、主机反馈更新都不发送/不施加；继续 Tick 不重复停震。
        xb.SetButton(Sdl.BTN_SOUTH, false);
        xb.SetButton(Sdl.BTN_EAST, true);
        xb.SetAxis(Sdl.AXIS_LEFTY, -12000);
        ps.SetButton(Sdl.BTN_EAST, false);
        ps.SetButton(Sdl.BTN_NORTH, true);
        ps.SetTouchpad(0, true, 0.5f, 0.5f, 0.9f);
        GamepadBridge.EnqueueFeedback(0, 1500, 1600, 1700, 1800);
        GamepadBridge.EnqueueFeedback(1, 2500, 2600, 2700, 2800);
        rig.Tick();
        rig.Tick();
        rig.Tick(false);
        Check.Equal(sendsBefore, Sends().Length, "断开期间及失焦 Tick 均不应 Send");
        Check.Equal(arrivalsBefore, Arrivals().Length, "断开期间不应 Arrival");
        Check.Equal(touchesBefore, Touches().Length, "断开期间不应 Touch");
        Check.Equal(xbAfterStop, xb.RumbleCount, "断开期间不应重复停震/施加震动（Xbox）");
        Check.Equal(psAfterStop, ps.RumbleCount, "断开期间不应重复停震/施加震动（PS5）");
        Check.Equal((0, 0), (LowOf(xb), HighOf(xb)), "断开期间物理震动保持停止");

        // 重连：全部重新 Arrival（mask 从 0 重新累积）、重报当前真实状态、应用断开期间待处理的最新反馈。
        GamepadBridge.IsConnected = true;
        sendsBefore = Sends().Length;
        arrivalsBefore = Arrivals().Length;
        xb.ResetRumbleLog();
        ps.ResetRumbleLog();
        rig.Tick();
        var arr = Arrivals().Skip(arrivalsBefore).ToArray();
        Check.Equal(2, arr.Length, "重连后应重新 Arrival 两槽");
        Check.Equal(new ArrivalRecord(0, 0x1, TypeXbox, XboxSupportedButtons, XboxCaps), arr[0], "重连后 slot0 Arrival");
        Check.Equal(new ArrivalRecord(1, 0x3, TypePs, Ps5SupportedButtons, Ps5Caps), arr[1], "重连后 slot1 Arrival");
        var re = GamepadBridge.Sends().Skip(sendsBefore).ToArray();
        Check.Equal(2, re.Length, "重连后应重报两槽当前状态");
        Check.Equal((FlagB, 0x3), (re[0].Buttons, re[0].Mask), "重连后 slot0 当前状态（A 已抬、B 按下）");
        Check.Equal(12000, re[0].Ly, "重连后 slot0 当前轴状态（LEFTY raw -12000 → ly +12000）");
        Check.Equal((FlagY, 0x3), (re[1].Buttons, re[1].Mask), "重连后 slot1 当前状态（B 已抬、Y 按下）");
        Check.Equal((1500, 1600), (LowOf(xb), HighOf(xb)), "重连后应恢复断开期间宿主最新的 slot0 反馈");
        Check.Equal((1700, 1800), (LeftOf(xb), RightOf(xb)), "重连后 slot0 扳机反馈恢复");
        Check.Equal((2500, 2600), (LowOf(ps), HighOf(ps)), "重连后应恢复断开期间宿主最新的 slot1 反馈");
        Check.Equal((2700, 2800), (LeftOf(ps), RightOf(ps)), "重连后 slot1 扳机反馈恢复");

        // 重连后触摸从干净状态重新开始（断开期间按下的手指在重连后是 DOWN 而不是 MOVE/UP）。
        var t = TouchesSince(touchesBefore, 1);
        Check.Equal(1, t.Length, "重连后触摸状态重新同步，应只有一次新的 DOWN");
        Check.Equal((TouchDown, 0), (t[0].Kind, t[0].Finger), "重连后触摸首事件为 DOWN");
        Check.Near(0.5f, t[0].X, 1e-4f, "重连后触摸 x");
    }
}
