namespace MoonlightWinUI;

/// <summary>ML_SetHdrOutput 返回值分类：只有 0（请求生效）和 1（成功降级 SDR）算成功，其余（含负数）一律失败。</summary>
public enum HdrOutputCallResult
{
    Effective = 0,
    Downgraded = 1,
    Failed = 2,
}

/// <summary>HDR 输出准备完成后应执行的动作。</summary>
public enum HdrStartAction
{
    /// <summary>以 effective HdrMode 启动会话（实际 HDR 已生效）。</summary>
    StartHdr = 0,
    /// <summary>以 SDR（HdrMode=0）启动会话。</summary>
    StartSdr = 1,
    /// <summary>SetHdrOutput(1) 返回 0 但实际输出未启用：调用方必须再调用 SetHdrOutput(false) 收口为 SDR，然后按 DecideAfterSdrReconcile 处理。</summary>
    ReconcileSdr = 2,
    /// <summary>输出初始化失败：必须安全关窗，绝不启动、重连或重试。</summary>
    CloseWithoutStart = 3,
}

/// <summary>一次 HDR 输出准备的纯决策结果；EffectiveHdrMode 只描述本次会话，不是持久偏好。</summary>
public readonly record struct HdrStartDecision(
    HdrStartAction Action,
    int EffectiveHdrMode,
    bool NotifySdrFallback,
    string Reason);

/// <summary>
/// HDR 输出与本次会话的实际模式决策（纯逻辑，无 WinUI / P/Invoke / 时钟，可直接链接进离线测试）。
/// 规则：
///  - 0=路径明确支持 HDR；1=HDR10/PQ；2=HLG；其它偏好值按 SDR 处理（与 native MS_SetHdrMode 一致）。
///  - 只有 _useChildVideo && _useWin32Stream 且 codec 不是 H264(1)/AV1(3) 时才允许请求 HDR；
///    纯 WinUI 备用路径（_useChildVideo=false）始终 SDR，绝不误请求 HDR。
///  - SetHdrOutput 返回 0：请求生效；返回 1：成功降级 SDR（可继续以 SDR 起流）；负数或其它值：失败，必须安全关窗且不再启动/重试。
///  - HDR 请求返回 0 但实际输出未启用（actualHdrOutputEnabled=false）：先以 SetHdrOutput(false) 本地收口 SDR，再起流。
///  - actualHdrOutputEnabled=null 表示旧原生库缺少查询导出：按 0 返回值信任，保持兼容。
///  - 本类不修改持久偏好；降级只影响 EffectiveHdrMode。
/// </summary>
public static class HdrSessionPolicy
{
    public const int SdrMode = 0;
    public const int Hdr10Mode = 1;
    public const int HlgMode = 2;

    /// <summary>规范化持久偏好：仅 1/2 视为 HDR 请求，其它按 SDR 处理。</summary>
    public static int NormalizePreference(int hdrMode)
        => hdrMode is Hdr10Mode or HlgMode ? hdrMode : SdrMode;

    /// <summary>只有 Win32 顶层 HDR 串流窗口且编码非 H264/AV1 时才允许请求 HDR；纯 WinUI 备用路径与原生子窗口路径一律 SDR。</summary>
    public static bool CanRequestHdr(bool useChildVideo, bool useWin32Stream, int codec)
        => useChildVideo && useWin32Stream && codec != 1 && codec != 3;

    /// <summary>只有 native 返回 0/1 算成功；负数、未知正数全部失败（失败必须关窗，不得起流或重试）。</summary>
    public static HdrOutputCallResult ClassifyOutputResult(int nativeResult)
        => nativeResult == 0 ? HdrOutputCallResult.Effective
            : nativeResult == 1 ? HdrOutputCallResult.Downgraded
            : HdrOutputCallResult.Failed;

    /// <summary>
    /// 根据一次 SetHdrOutput(requestedHdrOutput ? 1 : 0) 的返回值和实际输出状态得到下一步。
    /// requestedHdrOutput 必须是调用方实际传给 SetHdrOutput 的请求（本地不支持 HDR 时应为 false）。
    /// </summary>
    public static HdrStartDecision DecideAfterOutputSet(
        int preferredHdrMode,
        bool requestedHdrOutput,
        int nativeOutputResult,
        bool? actualHdrOutputEnabled = null)
    {
        var preferred = NormalizePreference(preferredHdrMode);
        var result = ClassifyOutputResult(nativeOutputResult);
        if (result == HdrOutputCallResult.Failed)
        {
            return new(HdrStartAction.CloseWithoutStart, SdrMode, false, $"output_call_failed:{nativeOutputResult}");
        }

        if (!requestedHdrOutput || preferred == SdrMode)
        {
            var notify = preferred != SdrMode;
            return new(HdrStartAction.StartSdr, SdrMode, notify, notify ? "hdr_path_unavailable" : "sdr_preference");
        }

        if (result == HdrOutputCallResult.Downgraded)
        {
            return new(HdrStartAction.StartSdr, SdrMode, true, "output_downgraded");
        }

        if (actualHdrOutputEnabled == false)
        {
            return new(HdrStartAction.ReconcileSdr, SdrMode, true, "actual_output_inactive");
        }

        return new(HdrStartAction.StartHdr, preferred, false, "hdr_enabled");
    }

    /// <summary>SetHdrOutput(1) 返回 0 但实际输出未启用后，调用 SetHdrOutput(false) 的收口结果；失败仍须关窗不起流。</summary>
    public static HdrStartDecision DecideAfterSdrReconcile(int preferredHdrMode, int nativeOutputResult)
    {
        if (ClassifyOutputResult(nativeOutputResult) == HdrOutputCallResult.Failed)
        {
            return new(HdrStartAction.CloseWithoutStart, SdrMode, false, $"sdr_reconcile_failed:{nativeOutputResult}");
        }

        var preferred = NormalizePreference(preferredHdrMode);
        var notify = preferred != SdrMode;
        return new(HdrStartAction.StartSdr, SdrMode, notify, notify ? "actual_output_inactive" : "sdr_preference");
    }
}
