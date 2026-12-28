using System;

namespace MoonlightWinUI;

/// <summary>
/// 设置页滚动的纯数学：无 WinUI 依赖、不读时钟、不保存状态，由主窗口传入并保存位置、速度与目标。
/// 逐帧用临界阻尼（ζ=1）解析积分：x'' + 2ωx' + ω²(x - target) = 0，ω = 30/s。
/// 速度是真实状态：同向连续滚轮保留速度、松手后自然滑行减速；反向/首次由主窗口清速度。
/// </summary>
public static class SettingsScrollMath
{
    /// <summary>滚轮一格（120 delta）的目标位移（DIP）。</summary>
    public const double WheelStepDip = 90.0;

    /// <summary>一格滚轮对应的 MouseWheelDelta。</summary>
    public const int WheelNotchDelta = 120;

    /// <summary>临界阻尼固有频率 ω（1/s）。</summary>
    public const double OmegaPerSec = 30.0;

    /// <summary>停稳吸附阈值：位置误差（DIP）。</summary>
    public const double SnapEpsilonDip = 0.05;

    /// <summary>停稳吸附阈值：速度（DIP/s），取 ω·位置阈值，避免高速过零时被误吸附。</summary>
    public const double SnapVelocityPerSec = OmegaPerSec * SnapEpsilonDip;

    /// <summary>滚轮目标结算结果。</summary>
    public readonly struct WheelTargetResult
    {
        public WheelTargetResult(double target, int direction, bool reversed, bool keepVelocity)
        {
            Target = target;
            Direction = direction;
            Reversed = reversed;
            KeepVelocity = keepVelocity;
        }

        /// <summary>新的目标偏移（DIP，向下为正），已钳位到 [0, max]。</summary>
        public double Target { get; }

        /// <summary>本次滚轮方向：-1 偏移减小（滚轮向上）；+1 偏移增大（滚轮向下）；0 无有效滚动。</summary>
        public int Direction { get; }

        /// <summary>本次方向与上次方向相反（且上次方向有效）。</summary>
        public bool Reversed { get; }

        /// <summary>true = 同向连续滚动，保留当前速度；false = 反向或新一轮，主窗口把速度清零。</summary>
        public bool KeepVelocity { get; }
    }

    /// <summary>单帧临界阻尼解析积分结果。</summary>
    public readonly struct SpringStepResult
    {
        public SpringStepResult(double offset, double velocityPerSec, bool settled)
        {
            Offset = offset;
            VelocityPerSec = velocityPerSec;
            Settled = settled;
        }

        /// <summary>本帧之后的实际偏移（DIP），已钳位到 [0, max]。</summary>
        public double Offset { get; }

        /// <summary>本帧之后的真实速度（DIP/s，向下为正）。</summary>
        public double VelocityPerSec { get; }

        /// <summary>true 表示已停稳并吸附到目标（调用方应把速度清零并停止渲染循环）。</summary>
        public bool Settled { get; }
    }

    /// <summary>
    /// 计算滚轮后的目标偏移（不改变当前位置与实际速度）。
    /// <para>同向连续滚动：在上次目标上累加，动画中也不丢格，KeepVelocity=true。</para>
    /// <para>反向滚动或停稳后的首次滚动：从当前视觉偏移起算，只走本次的位移；KeepVelocity=false，主窗口清旧速度。</para>
    /// <para>每满格 120 delta 对应 90 DIP，按 delta 比例支持分数格（高精度滚轮）；结果钳位到 [0, maxOffset]。</para>
    /// </summary>
    /// <param name="currentOffset">当前实际显示的偏移（DIP）。</param>
    /// <param name="currentTarget">当前追踪目标（DIP）。</param>
    /// <param name="wheelDelta">PointerRoutedEventArgs 的 MouseWheelDelta。</param>
    /// <param name="maxOffset">最大可滚动距离（DIP）。</param>
    /// <param name="lastDirection">上一次滚轮方向：-1/+1，0 表示无（已停稳或刚被触屏打断）。</param>
    public static WheelTargetResult ComputeWheelTarget(
        double currentOffset,
        double currentTarget,
        int wheelDelta,
        double maxOffset,
        int lastDirection)
    {
        var max = double.IsNaN(maxOffset) || maxOffset < 0 ? 0 : maxOffset;
        var offset = Clamp(currentOffset, 0, max);
        var target = Clamp(currentTarget, 0, max);

        if (wheelDelta == 0)
        {
            return new WheelTargetResult(target, lastDirection, false, true);   // 无滚动：不改方向、不算反向
        }

        if (max <= 0)
        {
            return new WheelTargetResult(0, 0, false, false);   // 放不下：归零并清方向/速度
        }

        // 与旧行为一致：滚轮向上（正 delta）→ 内容向前回看 → 偏移减小。
        var direction = wheelDelta > 0 ? -1 : 1;
        // 高精度滚轮/触控板可发小于一格的 delta：按比例折算格数（保留分数格），不把任意非零 delta 抬成整格。
        var notches = Math.Abs((double)wheelDelta) / WheelNotchDelta;

        var reversed = lastDirection != 0 && direction != lastDirection;
        var continuing = lastDirection != 0 && direction == lastDirection;

        // 同向：目标上累加；反向或首次：以当前看到的位置为准。
        var basis = continuing ? target : offset;
        var raw = basis + direction * notches * WheelStepDip;
        var newTarget = Clamp(raw, 0, max);

        return new WheelTargetResult(newTarget, direction, reversed, continuing);
    }

    /// <summary>临界阻尼弹簧在给定位置/速度/目标下的瞬时加速度（DIP/s²），用于诊断日志。</summary>
    public static double Acceleration(double currentOffset, double velocityPerSec, double targetOffset)
    {
        return OmegaPerSec * OmegaPerSec * (targetOffset - currentOffset) - 2.0 * OmegaPerSec * velocityPerSec;
    }

    /// <summary>
    /// 临界阻尼解析积分（真实 dt，单位秒；ζ=1，ω=30/s），不做固定帧步进近似。
    /// 令 e0 = x - target，b = v + ω·e0，则
    ///   e(dt) = (e0 + b·dt)·e^(-ωdt)，v(dt) = (v - ω·b·dt)·e^(-ωdt)，x(dt) = target + e(dt)。
    /// 撞到 [0, maxOffset] 边界即钳位并清速度；位置与速度同时进入吸附阈值时吸附到目标并清零速度。
    /// dt 为 0/负/NaN 不推进；dt 极大（ω·dt ≥ 50，含 +∞）视为已停稳。
    /// </summary>
    /// <param name="currentOffset">当前实际显示的偏移（DIP）。</param>
    /// <param name="velocityPerSec">当前真实速度（DIP/s，向下为正）。</param>
    /// <param name="targetOffset">追踪目标（DIP）。</param>
    /// <param name="maxOffset">最大可滚动距离（DIP）。</param>
    /// <param name="dtSeconds">距上一帧的真实经过秒数（来自单调高性能计数器）。</param>
    public static SpringStepResult AdvanceSpring(
        double currentOffset,
        double velocityPerSec,
        double targetOffset,
        double maxOffset,
        double dtSeconds)
    {
        var max = double.IsNaN(maxOffset) || maxOffset < 0 ? 0 : maxOffset;
        if (max <= 0)
        {
            return new SpringStepResult(0, 0, true);   // 没有可滚范围：归零停稳
        }

        var target = Clamp(targetOffset, 0, max);
        var x = Clamp(currentOffset, 0, max);
        var v = velocityPerSec;

        var scaled = OmegaPerSec * dtSeconds;   // 真实经过时间 × ω
        if (double.IsNaN(scaled) || scaled <= 0)
        {
            // 零时长/无效 dt：不推进；边界上朝外的速度按撞墙清掉；已在停稳阈值内则吸附。
            if (x <= 0 && v < 0 || x >= max && v > 0)
            {
                v = 0;
            }

            if (Math.Abs(x - target) <= SnapEpsilonDip && Math.Abs(v) <= SnapVelocityPerSec)
            {
                return new SpringStepResult(target, 0, true);
            }

            return new SpringStepResult(x, v, false);
        }

        if (scaled >= 50.0)
        {
            return new SpringStepResult(target, 0, true);   // 已充分收敛，也覆盖 dt=+∞
        }

        var error = x - target;
        var decay = Math.Exp(-scaled);
        var b = v + OmegaPerSec * error;
        var nextOffset = target + (error + b * dtSeconds) * decay;
        var nextVelocity = (v - OmegaPerSec * b * dtSeconds) * decay;

        // 边界：位置只在 [0, max] 内；撞到/越过边界立即钳位并清速度（不反弹、不带速度到下一帧）。
        if (nextOffset <= 0)
        {
            nextOffset = 0;
            nextVelocity = 0;
        }
        else if (nextOffset >= max)
        {
            nextOffset = max;
            nextVelocity = 0;
        }

        if (Math.Abs(nextOffset - target) <= SnapEpsilonDip && Math.Abs(nextVelocity) <= SnapVelocityPerSec)
        {
            return new SpringStepResult(target, 0, true);   // 位置、速度都进入阈值：吸附收尾
        }

        return new SpringStepResult(nextOffset, nextVelocity, false);
    }

    private static double Clamp(double value, double min, double max)
    {
        if (value < min)
        {
            return min;
        }

        if (value > max)
        {
            return max;
        }

        return value;
    }
}
