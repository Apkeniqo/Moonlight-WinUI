using System;

namespace MoonlightWinUI;

/// <summary>
/// DualSense / DualSense Edge 高级能力与反馈的纯策略：能力位、主机效果标志、单位换算、电池映射、体感请求节流。
/// 不访问 SDL/桥、不保存跨槽状态；GamepadRouter 负责按槽能力、线程与生命周期。
/// </summary>
internal static class GamepadAdvanced
{
    // Limelight.h LI_CCAP_*：Router 仅在真实 DS5/Edge、身份有效的槽上按真实能力/就绪状态设置。
    public const int CapFlagAccel = 0x10;
    public const int CapFlagGyro = 0x20;
    public const int CapFlagBatteryState = 0x40;
    public const int CapFlagRgbLed = 0x80;
    public const int CapFlagDs5HapticsPcm = 0x200;
    public const int AllCapFlags = CapFlagAccel | CapFlagGyro | CapFlagBatteryState | CapFlagRgbLed | CapFlagDs5HapticsPcm;

    // Limelight.h DS_EFFECT_*：主机回调 eventFlags 也是 DS5 raw output report 的 validFlag0 触发位。
    public const int DsEffectPayloadSize = 10;
    public const byte DsEffectRightTrigger = 0x04;
    public const byte DsEffectLeftTrigger = 0x08;
    public const byte DsEffectBothTriggers = DsEffectRightTrigger | DsEffectLeftTrigger;

    // Limelight.h LI_MOTION_TYPE_*。
    public const byte MotionTypeAccel = 0x01;
    public const byte MotionTypeGyro = 0x02;

    // Limelight.h LI_BATTERY_STATE_* / LI_BATTERY_PERCENTAGE_UNKNOWN。
    public const int BatteryStateUnknown = 0x00;
    public const int BatteryStateNotPresent = 0x01;
    public const int BatteryStateDischarging = 0x02;
    public const int BatteryStateCharging = 0x03;
    public const int BatteryStateNotCharging = 0x04;
    public const int BatteryStateFull = 0x05;
    public const int BatteryPercentageUnknown = 0xFF;

    // SDL3 SDL_PowerState 数值（SDL_power.h）。
    public const int SdlPowerOnBattery = 1;
    public const int SdlPowerNoBattery = 2;
    public const int SdlPowerCharging = 3;
    public const int SdlPowerCharged = 4;

    private const float DegreesPerRadian = 57.2957795f; // 180 / π，与上游 moonlight-qt 转换系数一致。

    /// <summary>
    /// 计算可通告的高级能力位：ACCEL/GYRO/BATTERY_STATE/RGB_LED 全部来自真实设备能力（DS4/DS5/Xbox 等通用功能，不绑定身份模式）。
    /// PCM 是 DS5/Edge 专属软件能力，调用方只能在本槽真实 DS5/Edge、DS5 身份有效且 USB 端点已确认 ready 时传 pcmReady=true；
    /// 其它任何位都不在此虚报。
    /// </summary>
    public static int CapabilityCaps(bool hasAccel, bool hasGyro, bool hasBattery, bool hasRgbLed, bool pcmReady)
    {
        int caps = 0;
        if (hasAccel) caps |= CapFlagAccel;
        if (hasGyro) caps |= CapFlagGyro;
        if (hasBattery) caps |= CapFlagBatteryState;
        if (hasRgbLed) caps |= CapFlagRgbLed;
        if (pcmReady) caps |= CapFlagDs5HapticsPcm;
        return caps;
    }

    /// <summary>自适应扳机（DS5 专属物理效果）只允许真实 DS5/Edge 且 DS5 身份有效（Auto/DualSense）的槽使用。</summary>
    public static bool CanUseDs5Effects(bool realDualSense, bool identity)
    {
        return realDualSense && identity;
    }

    /// <summary>PCM 通告必须同时满足：真实 DS5/Edge + DS5 身份有效 + 该槽 USB PCM 端点 ready。</summary>
    public static bool PcmCapAllowed(bool realDualSense, bool identity, bool endpointReady)
    {
        return realDualSense && identity && endpointReady;
    }

    /// <summary>只保留触发位；eventFlags 是主机自上次取走后变化的侧位，0 表示无可应用变化。</summary>
    public static byte TriggerChangeFlags(byte eventFlags)
    {
        return (byte)(eventFlags & DsEffectBothTriggers);
    }

    /// <summary>某侧或任意 payload 非零即表示当前存在非中立的自适应扳机效果。</summary>
    public static bool TriggerStateNonZero(byte typeLeft, byte typeRight, byte[]? left, byte[]? right)
    {
        if (typeLeft != 0 || typeRight != 0)
        {
            return true;
        }

        return PayloadNonZero(left) || PayloadNonZero(right);
    }

    private static bool PayloadNonZero(byte[]? payload)
    {
        if (payload is null)
        {
            return false;
        }

        for (int i = 0; i < payload.Length; i++)
        {
            if (payload[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>SDL 陀螺仪 rad/s → Limelight 要求的 deg/s；只做单位换算，有限值校验由路由负责。</summary>
    public static float GyroRadiansToDegrees(float radiansPerSecond)
    {
        return radiansPerSecond * DegreesPerRadian;
    }

    /// <summary>
    /// SDL_PowerState + 百分比 → Limelight 电池状态/百分比。
    /// 未知、错误、无电池状态不伪造数值（百分比 0xFF）；NOT_CHARGING 仅保留常量供协议映射。
    /// </summary>
    public static (int State, int Percent) MapSdlBattery(int sdlPowerState, int sdlPercent)
    {
        int percent = sdlPercent is >= 0 and <= 100 ? sdlPercent : BatteryPercentageUnknown;
        return sdlPowerState switch
        {
            SdlPowerOnBattery => (BatteryStateDischarging, percent),
            SdlPowerNoBattery => (BatteryStateNotPresent, BatteryPercentageUnknown),
            SdlPowerCharging => (BatteryStateCharging, percent),
            SdlPowerCharged => (BatteryStateFull, percent),
            _ => (BatteryStateUnknown, BatteryPercentageUnknown),
        };
    }

    /// <summary>主机报告周期（Hz，0 表示停用）→ Stopwatch 周期 ticks；非法/停用返回 0。</summary>
    public static long MotionPeriodTicks(long stopwatchFrequency, int reportRateHz)
    {
        if (reportRateHz <= 0 || stopwatchFrequency <= 0)
        {
            return 0;
        }

        double ticks = stopwatchFrequency / (double)reportRateHz;
        return Math.Max(1L, (long)Math.Round(ticks));
    }
}

/// <summary>
/// 单个运动传感器的上报节拍器（停止、复位与时间输入均由调用方提供，便于确定性测试）。
/// 第一次 TryConsume 立即到期；之后以累计周期为准，不因 UI Tick 抖动而长期漂移；
/// 落后超过一个周期时只发最新样本并跳到 now+周期，绝不补发突发帧。实际上限受 Tick 频率限制。
/// </summary>
internal struct MotionReportScheduler
{
    private long _nextDueTicks;

    public void Reset()
    {
        _nextDueTicks = 0;
    }

    public bool TryConsume(long nowTicks, long stopwatchFrequency, int reportRateHz)
    {
        long period = GamepadAdvanced.MotionPeriodTicks(stopwatchFrequency, reportRateHz);
        if (period == 0 || nowTicks < 0)
        {
            return false;
        }

        if (_nextDueTicks == 0)
        {
            _nextDueTicks = nowTicks + period;
            return true;
        }

        if (nowTicks < _nextDueTicks)
        {
            return false;
        }

        _nextDueTicks += period;
        if (_nextDueTicks <= nowTicks)
        {
            _nextDueTicks = nowTicks + period;
        }

        return true;
    }
}

/// <summary>
/// Router 与 SdlGamepad 高级反馈成员之间的窄适配层，集中此处以便与 layout 的最终命名/签名对齐。
/// 只做调用与异常降级；策略与生命周期在 GamepadAdvanced / GamepadRouter。
/// </summary>
internal static class GamepadAdvancedSdl
{
    public static string DevicePath(SdlGamepad pad) => pad.DevicePath ?? string.Empty;
    public static bool HasAccel(SdlGamepad pad) => pad.CapAccel;
    public static bool HasGyro(SdlGamepad pad) => pad.CapGyro;
    public static bool HasBattery(SdlGamepad pad)
    {
        try { return pad.CapBattery; }
        catch { return false; } // 电量读取异常不能阻止 Arrival/按键/震动
    }
    public static bool HasRgbLed(SdlGamepad pad) => pad.CapRgbLed;

    public static bool SetAdaptiveTriggers(SdlGamepad pad, byte eventFlags, byte typeLeft, byte typeRight, byte[] left, byte[] right)
    {
        return pad.SetAdaptiveTriggers(eventFlags, typeLeft, typeRight, left, right);
    }

    public static void ClearAdaptiveTriggers(SdlGamepad pad)
    {
        pad.ClearAdaptiveTriggers();
    }

    public static bool SetLed(SdlGamepad pad, byte r, byte g, byte b)
    {
        return pad.SetLed(r, g, b);
    }

    public static bool SetSensors(SdlGamepad pad, bool accelOn, bool gyroOn)
    {
        return pad.SetSensorEnabled(accelOn, gyroOn);
    }

    public static bool ReadAccel(SdlGamepad pad, out float x, out float y, out float z)
    {
        return pad.ReadAccel(out x, out y, out z);
    }

    public static bool ReadGyro(SdlGamepad pad, out float x, out float y, out float z)
    {
        return pad.ReadGyro(out x, out y, out z);
    }

    public static bool TryGetBattery(SdlGamepad pad, out int sdlPowerState, out int sdlPercent)
    {
        return pad.TryGetBattery(out sdlPowerState, out sdlPercent);
    }
}
