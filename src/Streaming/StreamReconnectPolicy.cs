using System;
using System.Net.Sockets;

namespace MoonlightWinUI;

/// <summary>
/// 原生 mlsession 的会话结束/中断分类（数值必须与 MS_GetEndInfo 的 kind 一致）。
/// None=还没有结束；Graceful=本地 Stop（不是主机终止）；AppExit=主机通知应用退出（error 0）；
/// HostError=主机侧显式错误（保护内容/帧转换/早期终止等，不自动重拉）；NetworkError=可重试的明确网络中断；
/// Unknown=歧义中断（如无法区分的 -1，需由本类结合主机主动探测再判定）；
/// NoGame/Refused/ServiceStopped=仅 resume 重连的终态失败（不得回退 /launch）。
/// </summary>
public enum StreamEndKind
{
    None = 0,
    Graceful = 1,
    AppExit = 2,
    HostError = 3,
    NetworkError = 4,
    Unknown = 5,
    NoGame = 6,
    Refused = 7,
    ServiceStopped = 8,
}

/// <summary>主机主动探测（TCP 可达性 + HTTPS /serverinfo currentgame）的结果。</summary>
public enum HostProbeOutcome
{
    NotRun = 0,
    /// <summary>连接超时/主机不可达：真正的网络失联证据。</summary>
    NetworkError = 1,
    /// <summary>主机可达且 currentgame == 原会话 appId，原游戏仍在运行。</summary>
    GameRunning = 2,
    /// <summary>主机可达但 currentgame == 0 或不是原应用：原游戏已退出，不得重试/重拉。</summary>
    NoGameOrOther = 3,
    /// <summary>主机可达但明确拒绝/证书或 TLS 异常/HTTP 或 XML 错误（不是网络中断证据）。</summary>
    Refused = 4,
    /// <summary>主机 TCP 可达但服务端口拒绝（Sunshine 已停止/重启中）。</summary>
    ServiceStopped = 5,
    /// <summary>主机 TCP 可达但游戏状态查询失败（非网络原因），无法确认原游戏仍在。</summary>
    ReachableUnknown = 6,
}

/// <summary>连接看门狗这一次采样应执行的动作（由 StreamWindow 按此执行，决策逻辑全部在纯函数里）。</summary>
public enum ReconnectDecision
{
    /// <summary>不处理（守卫/首帧前无明确分类/本地停止/非网络初始失败由原启动流程提示）。</summary>
    Ignore = 0,
    /// <summary>首连健康。</summary>
    Healthy = 1,
    /// <summary>重连后第一拍健康，继续观察下一拍。</summary>
    ReconnectHealthyTick = 2,
    /// <summary>重连后连续两拍健康：恢复成功，重置重试额度。</summary>
    ReconnectRecovered = 3,
    /// <summary>宽限期 / 首帧前等待 / native 仍在建立 / 热切换静默 / 探测到仍在运行先继续等。</summary>
    Wait = 4,
    /// <summary>确认需要自动重连：只能以 resume-only 方式重连。</summary>
    BeginReconnect = 5,
    /// <summary>原生分类为 Unknown（-1 等）：主动探测主机状态后再决定重试或关窗。</summary>
    ProbeUnknown = 6,
    /// <summary>主机通知应用退出（error 0 / 显式终止）：立即关窗不重试。</summary>
    CloseAppExit = 7,
    /// <summary>主机侧显式错误（-102..-104 或非 0 终止码）：立即关窗不重试。</summary>
    CloseHostError = 8,
    /// <summary>主机可达但原游戏已不在运行：立即关窗，绝不重新拉起。</summary>
    CloseNoGame = 9,
    /// <summary>主机明确拒绝 /resume 或返回 HTTP/TLS/证书类错误：立即关窗（不算网络中断）。</summary>
    CloseRefused = 10,
    /// <summary>主机端口明确不可用（服务已停止/重启中）：立即关窗。</summary>
    CloseServiceStopped = 11,
    /// <summary>Unknown（-1）且主机可达：即使同应用仍在运行也可能被另一客户端接管，保守关窗不自动重试。</summary>
    CloseUnknownReachable = 12,
    /// <summary>已用完重试额度：关窗并提示。</summary>
    GiveUp = 13,
    /// <summary>连接还在但视频包停滞（可能是静止画面）：先探测主机，不得直接重连或关窗。</summary>
    ProbeStall = 14,
}

/// <summary>看门狗每次采样的输入快照（纯数据，便于生产判定直接单测）。</summary>
public readonly record struct ReconnectWatchInputs
{
    public bool Closed { get; init; }
    public bool Demo { get; init; }
    public bool EndingRemoteApp { get; init; }
    public bool Reconnecting { get; init; }
    public bool Restarting { get; init; }
    public bool GaveUp { get; init; }

    /// <summary>原生最近一次会话结束分类（MS_GetEndInfo）。</summary>
    public StreamEndKind EndKind { get; init; }
    public bool HostNotified { get; init; }

    public bool Connected { get; init; }
    public bool Stalled { get; init; }
    public bool PacketsGrew { get; init; }
    public bool GotPacketsThisSession { get; init; }
    public int DecodedFrames { get; init; }
    /// <summary>MS_Status 返回码：0 空闲/停止，1 建立中，2 串流中，-1 失败。</summary>
    public int NativeState { get; init; }
    public bool InGrace { get; init; }
    public bool WasConnected { get; init; }
    public bool FirstFrameShown { get; init; }
    public bool LostBeforeFirstFrame { get; init; }
    public bool ResolutionSwitchPending { get; init; }
    /// <summary>本轮 StartStream 成功时刻起过了多少毫秒；未开始为 -1。</summary>
    public long SessionAgeMs { get; init; }
    public int Attempts { get; init; }
    public int MaxAttempts { get; init; }
    public int HealthyTicks { get; init; }
}

/// <summary>
/// 串流断线/重连的纯判定逻辑：无 WinUI、无 P/Invoke、无时钟，可直接链接进离线测试。
/// 规则：
///  - 主机正常终止/主机错误/仅 resume 的终态失败（无原游戏、明确拒绝、服务停止）优先级最高：立即关窗不重试；
///    但首连（或手动重启）时因证书/身份/服务等原因的失败仍交给原启动流程显示错误，不被静默关窗吞掉。
///  - 明确网络中断（NetworkError）保留有限次 resume-only 重试。
///  - 视频包停滞 1.5s 不等于断线：先主动探测；TCP 拒绝/明确无应用才关，仍连且原应用在运行就继续等
///    MLC 终止或明确网络错误（由 StreamWindow 限制探测频率），只有真超时/不可达才重试。
///  - Unknown（-1 等）不默认重试：主机可达（同应用在跑也可能被另一客户端接管）或证书/HTTP 错误一律关；
///    只有超时/不可达才重试。
/// </summary>
public static class StreamReconnectPolicy
{
    public const int DefaultMaxAttempts = 5;

    /// <summary>主机终止类分类：优先级高于 stalled/grace/首帧/重连中，发现即关窗。</summary>
    public static bool TryGetTerminalClose(StreamEndKind kind, out ReconnectDecision decision)
    {
        switch (kind)
        {
            case StreamEndKind.AppExit:
                decision = ReconnectDecision.CloseAppExit;
                return true;
            case StreamEndKind.HostError:
                decision = ReconnectDecision.CloseHostError;
                return true;
            case StreamEndKind.NoGame:
                decision = ReconnectDecision.CloseNoGame;
                return true;
            case StreamEndKind.Refused:
                decision = ReconnectDecision.CloseRefused;
                return true;
            case StreamEndKind.ServiceStopped:
                decision = ReconnectDecision.CloseServiceStopped;
                return true;
            default:
                decision = ReconnectDecision.Ignore;
                return false;
        }
    }

    public static bool IsTerminalClose(ReconnectDecision decision)
        => decision is ReconnectDecision.CloseAppExit
            or ReconnectDecision.CloseHostError
            or ReconnectDecision.CloseNoGame
            or ReconnectDecision.CloseRefused
            or ReconnectDecision.CloseServiceStopped
            or ReconnectDecision.CloseUnknownReachable;

    /// <summary>
    /// 首连（尚未出过帧/连上过）或手动参数重启期间，证书/身份/服务类失败要保持原启动错误提示，
    /// 不在这里静默关窗；AppExit / HostError（主机终止类）仍然优先立即关窗。
    /// </summary>
    public static bool PreservesStartupError(in ReconnectWatchInputs s)
    {
        if (s.EndKind is not (StreamEndKind.Refused or StreamEndKind.ServiceStopped or StreamEndKind.NoGame))
        {
            return false;
        }

        if (s.Restarting)
        {
            return true;
        }

        return s.Attempts == 0 && !s.WasConnected && !s.FirstFrameShown;
    }

    /// <summary>
    /// 看门狗一次采样后的判定。原生终态检查在最前（先于重连中/重启中/宽限期/首帧保护），
    /// 但首连/手动重启的非网络初始失败按 <see cref="PreservesStartupError"/> 留给原错误提示。
    /// </summary>
    public static ReconnectDecision Decide(in ReconnectWatchInputs s)
    {
        if (s.Closed || s.Demo || s.EndingRemoteApp)
        {
            return ReconnectDecision.Ignore;
        }

        // 1) 正常主机终止/主机错误/仅 resume 的终态失败：最高优先级，哪怕正在宽限期、等首帧、
        //    被 stalled 判为无包、或正在自动重连/手动重启中，都立即关窗不重试。
        if (TryGetTerminalClose(s.EndKind, out var terminal))
        {
            if (PreservesStartupError(s))
            {
                return ReconnectDecision.Ignore;   // 非网络初始失败：保留原 stage/错误提示与超时关闭
            }
            return terminal;
        }

        if (s.GaveUp)
        {
            return ReconnectDecision.Ignore;
        }

        if (s.Reconnecting || s.Restarting)
        {
            return ReconnectDecision.Ignore;   // 异步 stop/start 进行中，由异步路径检查 _closed 与终态
        }

        var maxAttempts = s.MaxAttempts > 0 ? s.MaxAttempts : DefaultMaxAttempts;
        var healthy = s.Connected && s.GotPacketsThisSession && !s.Stalled && s.DecodedFrames > 0;

        if (s.Attempts == 0)
        {
            // 热切换只豁免预期的视频静默，不把它算作恢复，也不忽略明确断开。
            if (s.Connected && s.ResolutionSwitchPending)
            {
                return ReconnectDecision.Wait;
            }

            if (healthy)
            {
                return ReconnectDecision.Healthy;
            }
        }
        else
        {
            // 只有连接仍在且连续两拍各自收到新包，才宣布恢复并重置重试额度。
            if (healthy && s.PacketsGrew)
            {
                return s.HealthyTicks >= 1
                    ? ReconnectDecision.ReconnectRecovered
                    : ReconnectDecision.ReconnectHealthyTick;
            }

            // 重连后正在等首帧：native 还在建立（1）或已开始握手但尚未出帧（2 且 connected）时等待；
            // 超过 15 秒不再干等，按中断分类继续判定（探测/重试/关闭，不会挂死）。
            if ((s.NativeState == 1 || (s.NativeState == 2 && s.Connected)) &&
                s.SessionAgeMs >= 0 && s.SessionAgeMs < 15000)
            {
                return ReconnectDecision.Wait;
            }
        }

        if (s.InGrace)
        {
            return ReconnectDecision.Wait;   // 建连宽限期内不判「断线」（恢复判定在上面，不受影响）
        }

        if (s.Attempts == 0 && !s.WasConnected && !s.LostBeforeFirstFrame)
        {
            // 首帧前：原生没有给出明确分类时维持原逻辑，不当作断线（交给原启动阶段/超时提示）；
            // 原生已明确分类的网络中断/未知才继续判定。
            if (s.EndKind is StreamEndKind.None or StreamEndKind.Graceful)
            {
                return ReconnectDecision.Ignore;
            }
        }

        ReconnectDecision interrupted;
        switch (s.EndKind)
        {
            case StreamEndKind.NetworkError:
                // 明确网络中断：保留有限重试（resume-only）。
                interrupted = s.Attempts >= maxAttempts
                    ? ReconnectDecision.GiveUp
                    : ReconnectDecision.BeginReconnect;
                break;

            case StreamEndKind.Unknown:
                // -1 等歧义中断：绝不直接当网络，先主动探测主机状态。
                interrupted = ReconnectDecision.ProbeUnknown;
                break;

            case StreamEndKind.None:
                if (s.Stalled)
                {
                    // 单独的视频包停滞（1.5s）可能是静止画面/主机暂时停止发送：先探测，绝不直接重连或关窗。
                    interrupted = ReconnectDecision.ProbeStall;
                }
                else
                {
                    // 原生失败/停止却没带分类：保守走主动探测。
                    interrupted = ReconnectDecision.ProbeUnknown;
                }
                break;

            case StreamEndKind.Graceful:
            default:
                // 本地 MS_Stop 的记录（例如我们自己为停滞/重启而 Stop）：不当作主机终止，也不自动重试。
                return ReconnectDecision.Ignore;
        }

        return interrupted;
    }

    /// <summary>
    /// Unknown（-1 等）解析：只有超时/不可达这类网络证据才重试。
    /// 主机可达（无论原游戏仍在运行、已退出、还是明确拒绝/证书或 HTTP 错误）一律关窗不重试：
    /// 立即 -1 且刚有包、无明显丢包/网络故障时，即使主机仍运行同应用，也可能是被另一客户端接管。
    /// </summary>
    public static ReconnectDecision ResolveUnknown(
        HostProbeOutcome probe,
        int attempts = 0,
        int maxAttempts = DefaultMaxAttempts)
    {
        var max = maxAttempts > 0 ? maxAttempts : DefaultMaxAttempts;
        ReconnectDecision RetryOrGiveUp()
            => attempts >= max ? ReconnectDecision.GiveUp : ReconnectDecision.BeginReconnect;

        switch (probe)
        {
            case HostProbeOutcome.GameRunning:
                // 主机可达且原游戏还在跑：-1 仍不默认重试（可能是另一客户端接管/本机手动断开），直接关窗。
                return ReconnectDecision.CloseUnknownReachable;

            case HostProbeOutcome.NoGameOrOther:
                return ReconnectDecision.CloseNoGame;

            case HostProbeOutcome.Refused:
            case HostProbeOutcome.ReachableUnknown:
                // 证书/TLS/HTTP/XML 错误不是网络中断证据，不能触发重连。
                return ReconnectDecision.CloseRefused;

            case HostProbeOutcome.ServiceStopped:
                return ReconnectDecision.CloseServiceStopped;

            case HostProbeOutcome.NetworkError:
                // 真正的超时/不可达：网络失联证据 → 有限重试。
                return RetryOrGiveUp();

            case HostProbeOutcome.NotRun:
            default:
                return ReconnectDecision.ProbeUnknown;   // 还没探测：必须主动探测主机状态
        }
    }

    /// <summary>
    /// 视频包停滞（native 尚未给任何终止分类）的探测结果解析：
    ///  - TCP 拒绝/明确无应用/明确拒绝 → 关窗不重试；
    ///  - 仍连且原应用在运行 → 暂时继续等 MLC 终止或明确网络错误（Wait，由 StreamWindow 限频再探测）；
    ///  - 真超时/不可达 → 网络失联，有限重试。
    /// </summary>
    public static ReconnectDecision ResolveStallProbe(
        HostProbeOutcome probe,
        int attempts = 0,
        int maxAttempts = DefaultMaxAttempts)
    {
        var max = maxAttempts > 0 ? maxAttempts : DefaultMaxAttempts;
        ReconnectDecision RetryOrGiveUp()
            => attempts >= max ? ReconnectDecision.GiveUp : ReconnectDecision.BeginReconnect;

        switch (probe)
        {
            case HostProbeOutcome.GameRunning:
                return ReconnectDecision.Wait;   // 主机可达且原游戏仍在运行：先继续等，不误关也不误重连

            case HostProbeOutcome.NoGameOrOther:
                return ReconnectDecision.CloseNoGame;

            case HostProbeOutcome.Refused:
            case HostProbeOutcome.ReachableUnknown:
                return ReconnectDecision.CloseRefused;

            case HostProbeOutcome.ServiceStopped:
                return ReconnectDecision.CloseServiceStopped;

            case HostProbeOutcome.NetworkError:
                return RetryOrGiveUp();

            case HostProbeOutcome.NotRun:
            default:
                return ReconnectDecision.ProbeStall;   // 还没探测：继续探测
        }
    }

    /// <summary>MLC 的 -100（无视频流量）/ -101（无完整帧）超时：视频传输不确定，不直接重试也不直接关，需探测。</summary>
    public static bool IsVideoTrafficTimeout(int errorCode)
        => errorCode is -100 or -101;

    /// <summary>
    /// -100/-101 视频超时（原生归 Unknown）的探测解析：主机可达且原应用仍在运行 → 探测已证明原会话仍在，
    /// 以 resume-only 有限重试（每轮最多 MaxAttempts，不会重新拉起应用）；无原游戏/拒绝/服务停止 → 关；
    /// 超时/不可达 → 重试；未探测 → 先探测。
    /// </summary>
    public static ReconnectDecision ResolveVideoTimeoutProbe(
        HostProbeOutcome probe,
        int attempts = 0,
        int maxAttempts = DefaultMaxAttempts)
    {
        var max = maxAttempts > 0 ? maxAttempts : DefaultMaxAttempts;
        ReconnectDecision RetryOrGiveUp()
            => attempts >= max ? ReconnectDecision.GiveUp : ReconnectDecision.BeginReconnect;

        switch (probe)
        {
            case HostProbeOutcome.GameRunning:
                return RetryOrGiveUp();

            case HostProbeOutcome.NoGameOrOther:
                return ReconnectDecision.CloseNoGame;

            case HostProbeOutcome.Refused:
            case HostProbeOutcome.ReachableUnknown:
                return ReconnectDecision.CloseRefused;

            case HostProbeOutcome.ServiceStopped:
                return ReconnectDecision.CloseServiceStopped;

            case HostProbeOutcome.NetworkError:
                return RetryOrGiveUp();

            case HostProbeOutcome.NotRun:
            default:
                return ReconnectDecision.ProbeUnknown;
        }
    }

    /// <summary>TCP 连接失败（SocketException.SocketErrorCode）到探测结果的纯映射。</summary>
    public static HostProbeOutcome ClassifySocketConnectFailure(SocketError code)
    {
        switch (code)
        {
            case SocketError.ConnectionRefused:
                return HostProbeOutcome.ServiceStopped;   // 主机 TCP 可达但服务端口拒绝
            case SocketError.TimedOut:
            case SocketError.HostUnreachable:
            case SocketError.NetworkUnreachable:
            case SocketError.NetworkDown:
            case SocketError.HostNotFound:
            case SocketError.TryAgain:
            case SocketError.NoData:
                return HostProbeOutcome.NetworkError;     // 超时/不可达：网络失联证据
            default:
                // 其它错误（参数/权限/地址族等）不是网络中断证据，保守关窗。
                return HostProbeOutcome.Refused;
        }
    }
}
