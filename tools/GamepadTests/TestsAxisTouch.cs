using MoonlightWinUI;

namespace GamepadTests;

/// <summary>摇杆轴极值/方向/扳机转换 + PS5 触摸板（DOWN/MOVE/UP/CANCEL、双指、失败重试/合并/取消）。</summary>
internal static partial class Tests
{
    // ---------------- 摇杆轴 ----------------

    private static void AxesExtremesAndYInversion()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();

        short[] samples = { short.MinValue, -16384, -1, 0, 1, 16384, short.MaxValue };
        var axes = new[]
        {
            (Sdl.AXIS_LEFTX, "LX", false, 0), (Sdl.AXIS_LEFTY, "LY", true, 1),
            (Sdl.AXIS_RIGHTX, "RX", false, 2), (Sdl.AXIS_RIGHTY, "RY", true, 3),
        };
        foreach (var (sdlAxis, name, inverted, field) in axes)
        {
            foreach (short raw in samples)
            {
                int before = Sends().Length;
                xb.SetAxis(sdlAxis, raw);
                rig.Tick();
                var ns = SendsSince(before, 0);
                Check.Equal(1, ns.Length, $"{name} 从旧值变到 raw={raw} 应产生一次 Send");
                var s = ns[0];
                Check.Equal(1, s.Mask, $"{name} Send mask");
                int actual = field switch { 0 => s.Lx, 1 => s.Ly, 2 => s.Rx, _ => s.Ry };
                int expected = inverted ? Math.Clamp(-(int)raw, short.MinValue, short.MaxValue) : raw;
                Check.Equal(expected, actual, $"{name} raw={raw} → Send（Y 取反饱和成“正朝上”）");
            }

            // 极值显式断言，避免依赖方向写反后仍自洽。
            short min = short.MinValue, max = short.MaxValue;
            xb.SetAxis(sdlAxis, min);
            rig.Tick();
            var lo = LastSend(0);
            xb.SetAxis(sdlAxis, max);
            rig.Tick();
            var hi = LastSend(0);
            if (inverted)
            {
                Check.Equal(32767, field == 1 ? lo.Ly : lo.Ry, $"{name} raw=-32768 应饱和为 +32767");
                Check.Equal(-32767, field == 1 ? hi.Ly : hi.Ry, $"{name} raw=+32767 应变为 -32767");
            }
            else
            {
                Check.Equal(-32768, field == 0 ? lo.Lx : lo.Rx, $"{name} raw=-32768 应直通");
                Check.Equal(32767, field == 0 ? hi.Lx : hi.Rx, $"{name} raw=+32767 应直通");
            }
        }
    }

    private static void AxesIndependentAndNoRepeat()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();

        // 四轴同时摆到一个已知状态。
        int before = Sends().Length;
        xb.SetAxis(Sdl.AXIS_LEFTX, 1000);
        xb.SetAxis(Sdl.AXIS_LEFTY, -2000);
        xb.SetAxis(Sdl.AXIS_RIGHTX, 3000);
        xb.SetAxis(Sdl.AXIS_RIGHTY, 4000);
        rig.Tick();
        var s = SendsSince(before, 0).Single();
        Check.Equal(1000, s.Lx, "LX");
        Check.Equal(2000, s.Ly, "LY（raw -2000 取反）");
        Check.Equal(3000, s.Rx, "RX");
        Check.Equal(-4000, s.Ry, "RY（raw 4000 取反）");

        // 稳定保持不重发。
        before = Sends().Length;
        rig.Tick();
        rig.Tick();
        Check.Equal(before, Sends().Length, "轴保持不动时不应重发");

        // 只动一轴，其余保持。
        before = Sends().Length;
        xb.SetAxis(Sdl.AXIS_RIGHTX, -777);
        rig.Tick();
        s = SendsSince(before, 0).Single();
        Check.Equal(-777, s.Rx, "单独改变 RX");
        Check.Equal(1000, s.Lx, "LX 保持");
        Check.Equal(2000, s.Ly, "LY 保持");
        Check.Equal(-4000, s.Ry, "RY 保持");

        // 回到中立。
        before = Sends().Length;
        xb.ReleaseAll();
        rig.Tick();
        CheckNeutral(SendsSince(before, 0).Single(), 1, "四轴回中");
    }

    // ---------------- 扳机（SDL Gamepad API 0..32767 → 0..255） ----------------

    private static void TriggersAnalogRange()
    {
        using var rig = new Rig();
        var xb = rig.Xbox();
        rig.Prepare();
        rig.Tick();
        Check.Equal(0, LastSend(0).Lt, "初始 lt 应为 0");
        Check.Equal(0, LastSend(0).Rt, "初始 rt 应为 0");

        // 未按：SDL raw -32768（映射后 0）→ 0
        int gp = InjectTrigger(xb, Sdl.AXIS_LEFT_TRIGGER, short.MinValue);
        Check.Equal(0, gp, "SDL 扳机 raw=-32768 映射后应为 0");
        rig.Tick();
        Check.Equal(0, LastSend(0).Lt, "扳机未按 lt=0");

        // 满按：SDL raw 32767（映射后 32767）→ 255
        gp = InjectTrigger(xb, Sdl.AXIS_LEFT_TRIGGER, short.MaxValue);
        Check.Equal(32767, gp, "SDL 扳机 raw=32767 映射后应为 32767");
        rig.Tick();
        var s = LastSend(0);
        Check.Equal(255, s.Lt, "左扳机满值应映射为 255");
        Check.Equal(0, s.Rt, "右扳机未按仍为 0");

        // 半程：raw 0 → 映射 16383 → 127
        gp = InjectTrigger(xb, Sdl.AXIS_LEFT_TRIGGER, 0);
        Check.Equal(16383, gp, "SDL 扳机 raw=0 映射后应为 16383");
        rig.Tick();
        Check.Equal(127, LastSend(0).Lt, "左扳机半程应四舍五入为 127（16383/32767*255=127.496）");

        // 多个注入点与生产转换保持四舍五入一致
        foreach (short raw in new[] { (short)-24576, (short)-16384, (short)-8192, (short)8192, (short)16384, (short)24576 })
        {
            int gpv = InjectTrigger(xb, Sdl.AXIS_LEFT_TRIGGER, raw);
            rig.Tick();
            Check.Equal(ExpectedTriggerByte(gpv), LastSend(0).Lt, $"左扳机 raw={raw}（映射值 {gpv}）→ byte");
            Check.Equal(0, LastSend(0).Rt, "此期间右扳机应保持 0");
        }

        // 右扳机独立工作，左右同时半程
        InjectTrigger(xb, Sdl.AXIS_LEFT_TRIGGER, 0);   // lt=127
        InjectTrigger(xb, Sdl.AXIS_RIGHT_TRIGGER, 32767); // rt=255
        rig.Tick();
        s = LastSend(0);
        Check.Equal(127, s.Lt, "左右同时：lt");
        Check.Equal(255, s.Rt, "右扳机满值 rt");

        InjectTrigger(xb, Sdl.AXIS_RIGHT_TRIGGER, short.MinValue);
        rig.Tick();
        s = LastSend(0);
        Check.Equal(127, s.Lt, "右扳机回中不影响 lt");
        Check.Equal(0, s.Rt, "右扳机回中 rt=0");

        // 稳定保持不重发
        int before = Sends().Length;
        rig.Tick();
        rig.Tick();
        Check.Equal(before, Sends().Length, "扳机保持不动不应重发");

        // 全部释放
        InjectTrigger(xb, Sdl.AXIS_LEFT_TRIGGER, short.MinValue);
        rig.Tick();
        Check.Equal(0, LastSend(0).Lt, "左扳机释放 lt=0");
        Check.Equal(0, LastSend(0).Rt, "rt 仍为 0");
    }

    // ---------------- 触摸板 ----------------

    private static void TouchSingleFingerDownMoveUp()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();
        Check.Equal(0, Touches().Length, "初始无 Touch 事件");

        // DOWN
        ps.SetTouchpad(0, true, 0.25f, 0.75f, 0.5f);
        rig.Tick();
        var t = Touches();
        Check.Equal(1, t.Length, "手指按下应产生一个 Touch 事件");
        Check.Equal(0, t[0].Slot, "Touch slot");
        Check.Equal(TouchDown, t[0].Kind, "Touch kind DOWN=1");
        Check.Equal(0, t[0].Finger, "Touch finger");
        Check.Near(0.25f, t[0].X, 1e-4f, "DOWN x");
        Check.Near(0.75f, t[0].Y, 1e-4f, "DOWN y");
        Check.Near(0.5f, t[0].Pressure, 1e-4f, "DOWN pressure");

        // 状态不变：不重复上报
        int before = Touches().Length;
        rig.Tick();
        rig.Tick();
        Check.Equal(before, Touches().Length, "手指位置/压力不变时不应重复上报");

        // MOVE（坐标变化）
        ps.SetTouchpad(0, true, 0.30f, 0.70f, 0.5f);
        rig.Tick();
        var m = TouchesSince(before, 0);
        Check.Equal(1, m.Length, "MOVE 应产生一个事件");
        Check.Equal(TouchMove, m[0].Kind, "MOVE kind=3");
        Check.Equal(0, m[0].Finger, "MOVE finger");
        Check.Near(0.30f, m[0].X, 1e-4f, "MOVE x");
        Check.Near(0.70f, m[0].Y, 1e-4f, "MOVE y");
        Check.Near(0.5f, m[0].Pressure, 1e-4f, "MOVE pressure");

        // 只改压力也算 MOVE
        before = Touches().Length;
        ps.SetTouchpad(0, true, 0.30f, 0.70f, 0.6f);
        rig.Tick();
        m = TouchesSince(before, 0);
        Check.Equal(1, m.Length, "压力变化应产生 MOVE");
        Check.Equal(TouchMove, m[0].Kind, "压力变化 kind=MOVE");
        Check.Near(0.6f, m[0].Pressure, 1e-4f, "压力变化的 pressure");

        // 不变不重发
        before = Touches().Length;
        rig.Tick();
        Check.Equal(before, Touches().Length, "MOVE 后状态不变不应重发");

        // UP：坐标以 SDL 释放时返回值为准
        ps.SetTouchpad(0, false, 0.30f, 0.70f, 0f);
        rig.Tick();
        var released = ps.ReadTouchpad(0);
        Check.False(released.Down, "SDL 层手指应已抬起");
        var u = TouchesSince(before, 0);
        Check.Equal(1, u.Length, "UP 应产生一个事件");
        Check.Equal(TouchUp, u[0].Kind, "UP kind=2");
        Check.Equal(0, u[0].Finger, "UP finger");
        Check.Near(released.X, u[0].X, 1e-4f, "UP x 与 SDL 读回一致");
        Check.Near(released.Y, u[0].Y, 1e-4f, "UP y 与 SDL 读回一致");
        Check.Near(released.Pressure, u[0].Pressure, 1e-4f, "UP pressure 与 SDL 读回一致");

        // 抬起后不重发；再次按下重新 DOWN
        before = Touches().Length;
        rig.Tick();
        rig.Tick();
        Check.Equal(before, Touches().Length, "抬起后不应重复 UP");
        ps.SetTouchpad(0, true, 0.6f, 0.2f, 0.8f);
        rig.Tick();
        var d2 = TouchesSince(before, 0);
        Check.Equal(1, d2.Length, "再次按下应重新 DOWN");
        Check.Equal(TouchDown, d2[0].Kind, "再次按下 kind=DOWN");
        Check.Near(0.6f, d2[0].X, 1e-4f, "再次按下 x");
        Check.Near(0.2f, d2[0].Y, 1e-4f, "再次按下 y");
        Check.Near(0.8f, d2[0].Pressure, 1e-4f, "再次按下 pressure");
    }

    private static void TouchTwoFingersInterleaved()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        // 两指同时按下（同一帧产生 finger 0、1 两个 DOWN）
        ps.SetTouchpad(0, true, 0.10f, 0.20f, 0.30f);
        ps.SetTouchpad(1, true, 0.80f, 0.90f, 0.40f);
        rig.Tick();
        var t = Touches();
        Check.Equal(2, t.Length, "两指同时按下应有两个 DOWN");
        Check.Equal((TouchDown, 0), (t[0].Kind, t[0].Finger), "第一指 DOWN");
        Check.Equal((TouchDown, 1), (t[1].Kind, t[1].Finger), "第二指 DOWN");
        Check.Near(0.10f, t[0].X, 1e-4f, "f0 DOWN x");
        Check.Near(0.20f, t[0].Y, 1e-4f, "f0 DOWN y");
        Check.Near(0.30f, t[0].Pressure, 1e-4f, "f0 DOWN pressure");
        Check.Near(0.80f, t[1].X, 1e-4f, "f1 DOWN x");
        Check.Near(0.90f, t[1].Y, 1e-4f, "f1 DOWN y");
        Check.Near(0.40f, t[1].Pressure, 1e-4f, "f1 DOWN pressure");

        // 两指都移动（按 finger 顺序各一条 MOVE）
        int before = Touches().Length;
        ps.SetTouchpad(0, true, 0.11f, 0.21f, 0.31f);
        ps.SetTouchpad(1, true, 0.81f, 0.91f, 0.41f);
        rig.Tick();
        var m = TouchesSince(before, 0);
        Check.Equal(2, m.Length, "两指移动应各有一个 MOVE");
        Check.Equal((TouchMove, 0), (m[0].Kind, m[0].Finger), "f0 MOVE");
        Check.Equal((TouchMove, 1), (m[1].Kind, m[1].Finger), "f1 MOVE");
        Check.Near(0.11f, m[0].X, 1e-4f, "f0 MOVE x");
        Check.Near(0.81f, m[1].X, 1e-4f, "f1 MOVE x");

        // 只动第二指：只有 finger 1 的 MOVE
        before = Touches().Length;
        ps.SetTouchpad(1, true, 0.82f, 0.92f, 0.42f);
        rig.Tick();
        m = TouchesSince(before, 0);
        Check.Equal(1, m.Length, "只动一指应只有一个 MOVE");
        Check.Equal((TouchMove, 1), (m[0].Kind, m[0].Finger), "只动 f1");

        // 抬起第一指，第二指保持按下
        before = Touches().Length;
        ps.SetTouchpad(0, false, 0.11f, 0.21f, 0f);
        rig.Tick();
        var u = TouchesSince(before, 0);
        Check.Equal(1, u.Length, "抬起一指应只有一个 UP");
        Check.Equal((TouchUp, 0), (u[0].Kind, u[0].Finger), "f0 UP");
        Check.True(ps.ReadTouchpad(1).Down, "SDL 层 f1 仍按下");

        // f1 保持不动：不重发
        before = Touches().Length;
        rig.Tick();
        Check.Equal(before, Touches().Length, "f1 保持不动不应重发");

        // 抬起第二指
        ps.SetTouchpad(1, false, 0.82f, 0.92f, 0f);
        rig.Tick();
        u = TouchesSince(before, 0);
        Check.Equal(1, u.Length, "抬起第二指应有一个 UP");
        Check.Equal((TouchUp, 1), (u[0].Kind, u[0].Finger), "f1 UP");
    }

    private static void TouchClampRanges()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        // 注入越界坐标/压力，生产必须钳制到 0..1。
        ps.SetTouchpad(0, true, -0.5f, 1.5f, 2.0f);
        rig.Tick();
        var t = Touches();
        Check.Equal(1, t.Length, "越界坐标仍应产生 DOWN");
        Check.True(t[0].X is >= 0f and <= 1f, $"x 应被钳制到 0..1，实际 {t[0].X}");
        Check.True(t[0].Y is >= 0f and <= 1f, $"y 应被钳制到 0..1，实际 {t[0].Y}");
        Check.True(t[0].Pressure is >= 0f and <= 1f, $"pressure 应被钳制到 0..1，实际 {t[0].Pressure}");
        Check.Near(0f, t[0].X, 1e-4f, "x=-0.5 应钳制为 0");
        Check.Near(1f, t[0].Y, 1e-4f, "y=1.5 应钳制为 1");
        Check.Near(1f, t[0].Pressure, 1e-4f, "pressure=2 应钳制为 1");

        // 另一侧越界
        int before = Touches().Length;
        ps.SetTouchpad(0, true, 2.0f, -3.0f, -1.0f);
        rig.Tick();
        var m = TouchesSince(before, 0);
        Check.Equal(1, m.Length, "越界移动仍应产生 MOVE");
        Check.Equal(TouchMove, m[0].Kind, "越界移动 kind");
        Check.Near(1f, m[0].X, 1e-4f, "x=2 应钳制为 1");
        Check.Near(0f, m[0].Y, 1e-4f, "y=-3 应钳制为 0");
        Check.Near(0f, m[0].Pressure, 1e-4f, "pressure=-1 应钳制为 0");
    }

    private static void TouchFocusLossCancelAndRefocus()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        ps.SetTouchpad(0, true, 0.20f, 0.30f, 0.40f);
        rig.Tick();
        ps.SetTouchpad(1, true, 0.60f, 0.70f, 0.80f);
        rig.Tick();
        Check.Equal(2, Touches().Length, "失焦前应有 f0/f1 的 DOWN");

        // 失焦：对两指各发一个 CANCEL(4)，压力为 0；坐标沿用本地缓存。
        int before = Touches().Length;
        rig.Tick(false);
        var c = TouchesSince(before, 0);
        Check.Equal(2, c.Length, "失焦应对两个仍按下手指各发一个 CANCEL");
        Check.Equal((TouchCancel, 0), (c[0].Kind, c[0].Finger), "f0 CANCEL");
        Check.Near(0.20f, c[0].X, 1e-4f, "f0 CANCEL x");
        Check.Near(0.30f, c[0].Y, 1e-4f, "f0 CANCEL y");
        Check.Near(0f, c[0].Pressure, 1e-4f, "f0 CANCEL pressure=0");
        Check.Equal((TouchCancel, 1), (c[1].Kind, c[1].Finger), "f1 CANCEL");
        Check.Near(0.60f, c[1].X, 1e-4f, "f1 CANCEL x");
        Check.Near(0.70f, c[1].Y, 1e-4f, "f1 CANCEL y");
        Check.Near(0f, c[1].Pressure, 1e-4f, "f1 CANCEL pressure=0");

        // 继续失焦不重发 CANCEL
        before = Touches().Length;
        rig.Tick(false);
        rig.Tick(false);
        Check.Equal(before, Touches().Length, "失焦持续期间不应重复 CANCEL");

        // 重聚焦：物理手指仍按下 → 重新 DOWN（不是 MOVE）
        before = Touches().Length;
        rig.Tick();
        var d = TouchesSince(before, 0);
        Check.Equal(2, d.Length, "重聚焦后仍按下的两指应重新 DOWN");
        Check.Equal((TouchDown, 0), (d[0].Kind, d[0].Finger), "重聚焦 f0 DOWN");
        Check.Equal((TouchDown, 1), (d[1].Kind, d[1].Finger), "重聚焦 f1 DOWN");
        Check.Near(0.20f, d[0].X, 1e-4f, "重聚焦 f0 DOWN x");
        Check.Near(0.40f, d[0].Pressure, 1e-4f, "重聚焦 f0 DOWN pressure");

        // 之后恢复正常 MOVE/UP
        before = Touches().Length;
        ps.SetTouchpad(0, true, 0.25f, 0.35f, 0.45f);
        rig.Tick();
        var m = TouchesSince(before, 0);
        Check.Equal(1, m.Length, "重聚焦后 MOVE 正常");
        Check.Equal((TouchMove, 0), (m[0].Kind, m[0].Finger), "重聚焦后 f0 MOVE");
    }

    // 现实现：每指维护“主机已确认状态”(confirmed)，与当前样本比较生成 DOWN/MOVE/UP；
    // 发送失败不推进 confirmed，下一拍直接用最新样本重试（没有事件队列/积压合并）。
    private static void TouchFailureRetriesLatestSampleAndCancel()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        // 1) DOWN 发送失败：confirmed 保持“未按下”，下一拍用最新样本重新 DOWN（不补发旧状态）。
        GamepadBridge.TouchResult = -5;
        int calls = Touches().Length;
        ps.SetTouchpad(0, true, 0.10f, 0.10f, 0.50f);
        rig.Tick();
        var c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "Touch 失败时每拍只尝试当前手指一次");
        Check.Equal((TouchDown, 0), (c[0].Kind, c[0].Finger), "首次尝试为 DOWN");
        Check.Near(0.10f, c[0].X, 1e-4f, "首次 DOWN x");

        calls = Touches().Length;
        ps.SetTouchpad(0, true, 0.20f, 0.20f, 0.50f);
        rig.Tick();
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "失败后下一拍只重试一次");
        Check.Equal((TouchDown, 0), (c[0].Kind, c[0].Finger), "DOWN 未确认前移动后仍重试 DOWN（不是 MOVE，也不补发旧坐标）");
        Check.Near(0.20f, c[0].X, 1e-4f, "重试 DOWN 使用最新样本 x=0.20");

        calls = Touches().Length;
        ps.SetTouchpad(0, true, 0.30f, 0.30f, 0.50f);
        rig.Tick();
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "仍失败时下一拍继续重试一次");
        Check.Equal(TouchDown, c[0].Kind, "仍为 DOWN");
        Check.Near(0.30f, c[0].X, 1e-4f, "重试 DOWN 使用最新样本 x=0.30");

        // 2) 恢复：下一拍按最新样本发送 DOWN 成功并确认；之后无变化不重发。
        GamepadBridge.TouchResult = 0;
        calls = Touches().Length;
        rig.Tick();
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "恢复后只发送一条 DOWN");
        Check.Equal((TouchDown, 0), (c[0].Kind, c[0].Finger), "恢复后发送 DOWN");
        Check.Near(0.30f, c[0].X, 1e-4f, "恢复后 DOWN 为最新坐标 0.30");
        calls = Touches().Length;
        rig.Tick();
        rig.Tick();
        Check.Equal(calls, Touches().Length, "DOWN 已确认且无变化不应重发");

        // 3) MOVE 失败重试：不推进 confirmed，下一拍仍用最新样本发 MOVE。
        GamepadBridge.TouchResult = -5;
        calls = Touches().Length;
        ps.SetTouchpad(0, true, 0.40f, 0.40f, 0.50f);
        rig.Tick();
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "MOVE 失败一次尝试");
        Check.Equal((TouchMove, 0), (c[0].Kind, c[0].Finger), "首次 MOVE");
        Check.Near(0.40f, c[0].X, 1e-4f, "首次 MOVE x=0.40");
        calls = Touches().Length;
        ps.SetTouchpad(0, true, 0.50f, 0.50f, 0.50f);
        rig.Tick();
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "MOVE 失败后下一拍重试");
        Check.Equal(TouchMove, c[0].Kind, "仍为 MOVE");
        Check.Near(0.50f, c[0].X, 1e-4f, "重试 MOVE 使用最新样本 0.50");
        GamepadBridge.TouchResult = 0;
        calls = Touches().Length;
        rig.Tick();
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "MOVE 恢复后发送一条");
        Check.Equal(TouchMove, c[0].Kind, "恢复后 MOVE");
        Check.Near(0.50f, c[0].X, 1e-4f, "恢复后 MOVE 为最新坐标 0.50");
        Check.Equal(0, Touches().Count(t => t.Rc == 0 && t.Kind == TouchMove && Math.Abs(t.X - 0.40f) < 1e-3f), "失败期间被取代的旧 MOVE(0.40) 从未成功、不补发");

        // 4) UP 失败：confirmed 仍为按下 → 下一拍重试 UP；随后失焦对“已确认按下”的手指发 CANCEL。
        GamepadBridge.TouchResult = -5;
        ps.SetTouchpad(0, false, 0.50f, 0.50f, 0f);
        rig.Tick(); // UP 失败 → confirmed 仍 down(0.50)
        calls = Touches().Length;
        Check.Equal(TouchUp, Touches().Last().Kind, "抬起失败：尝试 UP");
        rig.Tick(); // 重试 UP 仍失败
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "UP 失败后下一拍重试一次");
        Check.Equal(TouchUp, c[0].Kind, "仍为 UP");

        GamepadBridge.TouchResult = 0;
        calls = Touches().Length;
        rig.Tick(false); // 失焦：confirmed.Down=true → CANCEL（confirmed 坐标、pressure=0）
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "UP 尚未确认的手指失焦时发送一条 CANCEL（不先补发 UP）");
        Check.Equal((TouchCancel, 0), (c[0].Kind, c[0].Finger), "失焦 CANCEL");
        Check.Near(0.50f, c[0].X, 1e-4f, "CANCEL 使用 confirmed 坐标 x=0.50");
        Check.Near(0.50f, c[0].Y, 1e-4f, "CANCEL 使用 confirmed 坐标 y=0.50");
        Check.Near(0f, c[0].Pressure, 1e-4f, "CANCEL pressure=0");
        calls = Touches().Length;
        rig.Tick(false);
        Check.Equal(calls, Touches().Length, "CANCEL 确认后持续失焦不重复");

        // 5) CANCEL 失败重试：confirmed 保留，下次失焦 Tick 继续重试，成功后不再发。
        ps.SetTouchpad(0, true, 0.60f, 0.65f, 0.70f);
        rig.Tick(); // 重聚焦：重新 DOWN 成功
        Check.Equal(TouchDown, Touches().Last().Kind, "失焦后重新按下 DOWN 成功");
        calls = Touches().Length;
        ps.SetTouchpad(0, true, 0.60f, 0.65f, 0.70f);
        // 直接失焦并让 CANCEL 失败
        GamepadBridge.TouchResult = -5;
        rig.Tick(false);
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "失焦 CANCEL 失败一次");
        Check.Equal(TouchCancel, c[0].Kind, "尝试 CANCEL");
        Check.Near(0.60f, c[0].X, 1e-4f, "失败的 CANCEL 使用 confirmed x");
        GamepadBridge.TouchResult = 0;
        calls = Touches().Length;
        rig.Tick(false); // 重试 CANCEL 成功
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "失焦持续：CANCEL 失败后下一拍重试并成功");
        Check.Equal(TouchCancel, c[0].Kind, "重试仍为 CANCEL");
        calls = Touches().Length;
        rig.Tick(false);
        Check.Equal(calls, Touches().Length, "CANCEL 成功后不再重复");

        // 重聚焦：物理手指仍按下 → 重新 DOWN（confirmed 已清）。
        calls = Touches().Length;
        rig.Tick(true);
        c = TouchesSince(calls, 0);
        Check.Equal(1, c.Length, "重聚焦后重新 DOWN");
        Check.Equal(TouchDown, c[0].Kind, "重聚焦 DOWN");
        Check.Near(0.60f, c[0].X, 1e-4f, "重聚焦 DOWN 当前坐标 x=.60");
    }

    private static void TouchUnsupportedDisablesSessionUntilReset()
    {
        using var rig = new Rig();
        var ps = rig.Ps5();
        rig.Prepare();
        rig.Tick();

        // 主机返回 -5501：本会话不再调用 Touch。
        GamepadBridge.TouchResult = -5501;
        ps.SetTouchpad(0, true, 0.20f, 0.30f, 0.40f);
        rig.Tick();
        Check.Equal(1, Touches().Length, "-5501：首次触摸尝试调用一次");
        Check.Equal((TouchDown, 0), (Touches()[^1].Kind, Touches()[^1].Finger), "首次尝试是 f0 DOWN");

        GamepadBridge.TouchResult = 0;
        ps.SetTouchpad(0, true, 0.25f, 0.35f, 0.45f);
        rig.Tick();               // f0 移动：不应再调用
        ps.SetTouchpad(1, true, 0.70f, 0.80f, 0.90f);
        rig.Tick();               // f1 按下：不应再调用
        rig.Tick(false);          // 失焦：无 confirmed 按下（DOWN 未确认）→ 不应调用
        rig.Tick(true);           // 重聚焦：仍不应调用
        rig.Tick();
        Check.Equal(1, Touches().Length, "-5501 后本会话停止上报触摸（变化/失焦/重聚焦均不再调用）");

        // 重连（IsConnected true→false→true）复位触摸支持：重新尝试。
        GamepadBridge.IsConnected = false;
        rig.Tick();
        GamepadBridge.IsConnected = true;
        int before = Touches().Length;
        rig.Tick();
        var resumed = TouchesSince(before, 0);
        Check.Equal(2, resumed.Length, "重连会话复位后应对两个仍按下的手指重新 DOWN");
        Check.Equal((TouchDown, 0), (resumed[0].Kind, resumed[0].Finger), "复位后 f0 DOWN");
        Check.Near(0.25f, resumed[0].X, 1e-4f, "复位后 f0 使用当前物理坐标 .25");
        Check.Equal((TouchDown, 1), (resumed[1].Kind, resumed[1].Finger), "复位后 f1 DOWN");
        Check.Near(0.70f, resumed[1].X, 1e-4f, "复位后 f1 使用当前物理坐标 .70");

        // Prepare 也会复位：先触发新的 -5501，再 Prepare 后应恢复尝试。
        GamepadBridge.TouchResult = -5501;
        ps.SetTouchpad(1, true, 0.75f, 0.80f, 0.90f);
        rig.Tick(); // f1 MOVE → -5501
        Check.Equal(TouchMove, Touches()[^1].Kind, "Prepare 前触发 -5501 的是 f1 MOVE");
        GamepadBridge.TouchResult = 0;
        before = Touches().Length;
        rig.Tick();
        Check.Equal(before, Touches().Length, "-5501 后 MOVE 不再重试");
        rig.Prepare();
        rig.Tick(); // 新会话：两指仍按下 → 重新 DOWN
        resumed = TouchesSince(before, 0);
        Check.Equal(2, resumed.Length, "Prepare 复位后重新 DOWN 两指");
        Check.Equal((TouchDown, 0), (resumed[0].Kind, resumed[0].Finger), "Prepare 复位后 f0 DOWN");
        Check.Equal((TouchDown, 1), (resumed[1].Kind, resumed[1].Finger), "Prepare 复位后 f1 DOWN");
    }
}
