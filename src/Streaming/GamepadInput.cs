using System;

namespace MoonlightWinUI;

/// <summary>
/// 串流手柄输入入口（由窗口 UI 定时器调用，仅 UI 线程使用，无 UI 依赖）。
///
/// 架构：GamepadInput（SDL 生命周期 + 异常保护）→ GamepadRouter（槽 0..3 路由/重试/失焦中立/震动）
/// → SdlGamepad（SDL3 设备读取/能力/触摸，已移除旧 XInput 并行实现）→ GamepadBridge（原生 MLC）。
///
/// 用法（串流生命周期）：
///   Prepare()               启动前刷新设备、清上轮状态，返回初始活动槽位 mask 供 GamepadBridge.SetLaunchMask；
///   Tick(focused)           每个 UI Tick 调用；内部以 GamepadBridge.IsConnected 判断就绪，未就绪只维护本地设备；
///   Suspend()               停流/关闭：停震、清按键并撤销注册、清空本地缓存，供重连后全部重报；
///   Dispose()               释放并退出本实例初始化的 SDL 手柄子系统。
///
/// 开关（xboxEnabled / dualSenseEnabled）在构造时固定：只枚举并上报启用的设备类型，其余静默忽略。
/// 所有日志只经 log 委托输出，委托异常不影响串流；任何 SDL/桥接异常都被捕获降级，不会抛给窗口。
/// </summary>
internal sealed class GamepadInput : IDisposable
{
    private readonly Action<string> _log;
    private readonly bool _xboxEnabled;
    private readonly bool _dualSenseEnabled;
    private GamepadRouter? _router;
    private bool _sdlInitialized;
    private bool _sdlFailed;
    private bool _disposed;
    private bool _tickErrorLogged;

    public GamepadInput(Action<string> log, bool xboxEnabled = true, bool dualSenseEnabled = true)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _xboxEnabled = xboxEnabled;
        _dualSenseEnabled = dualSenseEnabled;
    }

    /// <summary>
    /// 刷新设备、清空上轮本地状态，返回初始活动槽位位图（bit(slot)，低 4 位）。
    /// SDL 不可用、两侧开关都关闭或无可用设备时返回 0。不向主机发送任何事件。
    /// </summary>
    public int Prepare()
    {
        if (_disposed)
        {
            return 0;
        }
        if (!_xboxEnabled && !_dualSenseEnabled)
        {
            return 0;
        }
        try
        {
            if (!EnsureSdl())
            {
                return 0;
            }
            _router ??= new GamepadRouter(Log, _xboxEnabled, _dualSenseEnabled);
            int mask = _router.Prepare();
            Log($"[Gamepad] Prepare: 初始活动 mask=0x{mask:X}（xbox={_xboxEnabled} dualsense={_dualSenseEnabled}）");
            return mask;
        }
        catch (Exception ex)
        {
            Log("[Gamepad] Prepare 异常，本次手柄不可用: " + ex.Message);
            return 0;
        }
    }

    /// <summary>
    /// 每个 UI Tick 调用。focused=false 时输入强制中立、触摸 CANCEL、停震；不会撤销 Arrival 注册。
    /// 未就绪（GamepadBridge.IsConnected=false）时不发送、停震并清本地注册；就绪后自动重报。
    /// </summary>
    public void Tick(bool focused)
    {
        if (_disposed)
        {
            return;
        }
        if (!_xboxEnabled && !_dualSenseEnabled)
        {
            return;
        }
        try
        {
            if (!EnsureSdl())
            {
                return;
            }
            _router ??= new GamepadRouter(Log, _xboxEnabled, _dualSenseEnabled);
            _router.Tick(focused);
            _tickErrorLogged = false;
        }
        catch (Exception ex)
        {
            // 任何异常都不影响串流：本轮跳过，下个 Tick 自动重试；日志限频。
            if (!_tickErrorLogged)
            {
                _tickErrorLogged = true;
                Log("[Gamepad] Tick 异常，本轮手柄输入/震动跳过: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// 挂起：停震、清按键并撤销注册（尽力逐槽发清位全零事件）、关闭 SDL 手柄并清空本地缓存供重连。
    /// 之后再次 Tick（IsConnected=true）或 Prepare() 会重新枚举并全部重报。
    /// </summary>
    public void Suspend()
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            _router?.Suspend();
        }
        catch (Exception ex)
        {
            Log("[Gamepad] Suspend 异常: " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _router?.Dispose();
        }
        catch (Exception ex)
        {
            Log("[Gamepad] Dispose 异常: " + ex.Message);
        }
        _router = null;
        if (_sdlInitialized)
        {
            _sdlInitialized = false;
            try
            {
                Sdl3.Shutdown();
            }
            catch (Exception ex)
            {
                Log("[Gamepad] 关闭 SDL 手柄子系统异常: " + ex.Message);
            }
        }
    }

    private bool EnsureSdl()
    {
        if (_sdlInitialized)
        {
            return true;
        }
        if (_sdlFailed)
        {
            return false;
        }
        if (!Sdl3.Initialize(out string error))
        {
            _sdlFailed = true;
            Log("[Gamepad] SDL3 手柄子系统初始化失败，手柄不可用: " + error);
            return false;
        }
        _sdlInitialized = true;
        Log("[Gamepad] SDL3 手柄子系统已就绪（无视频子系统）");
        return true;
    }

    /// <summary>日志仅委托给窗口注入的回调；回调自身异常一律吞掉，绝不影响串流。</summary>
    private void Log(string message)
    {
        try
        {
            _log(message);
        }
        catch
        {
            // 日志委托异常不影响串流
        }
    }
}
