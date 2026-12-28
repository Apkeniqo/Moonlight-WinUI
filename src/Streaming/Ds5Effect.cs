using System;

namespace MoonlightWinUI;

/// <summary>
/// DualSense / DualSense Edge 自适应扳机效果包的纯构造器（不依赖 SDL / WinUI，可直接离线测试）。
/// <para>
/// 本工程的实际运行时是 SDL3（SDL3.dll 3.4.18）：<c>SDL_SendGamepadEffect</c> 直接接收
/// <c>DualSenseOutputReport</c>/<c>DS5EffectsState_t</c> 的 47 字节内容块（不含报告 ID）。
/// SDL3 的 PS5 HIDAPI 驱动负责加封装：USB 为报告 0x02 + 47 字节状态（48 字节），
/// 蓝牙为 0x31 + tag/seq + 0x10 + 47 字节状态 + CRC32（78 字节）。
/// </para>
/// <para>
/// 这里只生成“选择性更新”块：<c>ucEnableBits1</c> 仅包含本次变化的触发器有效位
/// （0x04 右、0x08 左），其余字节全部为 0 且不置震动/音频/灯光有效位。
/// 因此下发自适应扳机不会覆盖 SDL 通过 <c>SDL_RumbleJoystick</c> 维护的普通震动，
/// 也不会覆盖 <c>SDL_SetGamepadLED</c> 维护的光条颜色；两类反馈使用互不相同的有效位。
/// </para>
/// </summary>
internal static class Ds5Effect
{
    /// <summary>DS5EffectsState_t 的字节数：传给 SDL_SendGamepadEffect 的 effect 数据长度（不含报告 ID）。</summary>
    public const int StateSize = 47;

    /// <summary>协议中每侧扳机附带的不透明参数字节数（SDK/MLC DS_EFFECT_PAYLOAD_SIZE）。</summary>
    public const int TriggerPayloadSize = 10;

    /// <summary>每侧效果槽的字节数：1 字节效果类型 + 10 字节参数。</summary>
    public const int TriggerEffectSize = 1 + TriggerPayloadSize;

    /// <summary>右扳机效果槽（类型 + 10 字节参数）在状态块中的偏移。</summary>
    public const int RightTriggerOffset = 10;

    /// <summary>左扳机效果槽（类型 + 10 字节参数）在状态块中的偏移。</summary>
    public const int LeftTriggerOffset = 21;

    /// <summary>ucEnableBits1 的右扳机效果有效位（DS_EFFECT_RIGHT_TRIGGER）。</summary>
    public const byte EnableRightTrigger = 0x04;

    /// <summary>ucEnableBits1 的左扳机效果有效位（DS_EFFECT_LEFT_TRIGGER）。</summary>
    public const byte EnableLeftTrigger = 0x08;

    /// <summary>仅保留两个扳机效果有效位；其它位绝不从调用方透传进有效位字节。</summary>
    public const byte TriggerEnableMask = EnableRightTrigger | EnableLeftTrigger;

    /// <summary>
    /// 关闭（无阻力）效果类型。清除阻力不是把有效位清零，而是置对应有效位并写入
    /// “OFF(0x05) + 10 个 0 字节”，否则手柄会保留旧效果。
    /// </summary>
    public const byte ClearTriggerType = 0x05;

    /// <summary>
    /// 构造 47 字节的 DS5 状态块，只更新 <paramref name="eventFlags"/> 标出的扳机侧。
    /// </summary>
    /// <param name="eventFlags">0x04=右扳机变化，0x08=左扳机变化；其它位忽略。</param>
    /// <param name="typeLeft">左扳机效果类型（原样）；0x05=关闭。</param>
    /// <param name="typeRight">右扳机效果类型（原样）；0x05=关闭。</param>
    /// <param name="left">左扳机 10 字节不透明参数；左扳机被选中时至少 10 字节。</param>
    /// <param name="right">右扳机 10 字节不透明参数；右扳机被选中时至少 10 字节。</param>
    /// <returns>新分配的 47 字节状态块；未被选中的侧保持全 0。</returns>
    /// <exception cref="ArgumentException">被选中的侧参数不足 10 字节。</exception>
    public static byte[] CreateTriggerState(byte eventFlags, byte typeLeft, byte typeRight,
        ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        byte enabled = (byte)(eventFlags & TriggerEnableMask);
        if ((enabled & EnableLeftTrigger) != 0 && left.Length < TriggerPayloadSize)
        {
            throw new ArgumentException("左扳机参数至少需要 10 字节。", nameof(left));
        }
        if ((enabled & EnableRightTrigger) != 0 && right.Length < TriggerPayloadSize)
        {
            throw new ArgumentException("右扳机参数至少需要 10 字节。", nameof(right));
        }

        byte[] state = new byte[StateSize];
        state[0] = enabled; // ucEnableBits1：仅本次变化的扳机侧；不置震动/LED 有效位。

        if ((enabled & EnableRightTrigger) != 0)
        {
            state[RightTriggerOffset] = typeRight;
            right.Slice(0, TriggerPayloadSize)
                .CopyTo(state.AsSpan(RightTriggerOffset + 1, TriggerPayloadSize));
        }
        if ((enabled & EnableLeftTrigger) != 0)
        {
            state[LeftTriggerOffset] = typeLeft;
            left.Slice(0, TriggerPayloadSize)
                .CopyTo(state.AsSpan(LeftTriggerOffset + 1, TriggerPayloadSize));
        }

        return state;
    }

    /// <summary>两侧都关闭自适应阻力的 47 字节状态块：有效位 0x0C，两侧均为 OFF(0x05)+10 个 0。</summary>
    public static byte[] CreateClearState()
    {
        ReadOnlySpan<byte> zeros = stackalloc byte[TriggerPayloadSize];
        return CreateTriggerState(TriggerEnableMask, ClearTriggerType, ClearTriggerType, zeros, zeros);
    }
}
