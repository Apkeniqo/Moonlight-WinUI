using System;
using System.Threading.Tasks;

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
///   Suspend()               停流/关闭：停震、释放自适应扳机阻力、停用体感传感器、清按键并撤销注册、清空本地缓存，供重连后全部重报；
///   Dispose()               释放并退出本实例初始化的 SDL 手柄子系统，并回收本会话启用的 PCM/端点资源。
///
/// 高级能力按槽真实能力开放：ACCEL/GYRO/BATTERY_STATE/RGB_LED 为通用能力（如 DS4 体感/灯光、Xbox 电量）；
/// 自适应扳机与 PCM 0x200 只给真实 DS5/Edge 且 DS5 身份有效（Auto/DualSense）；PCM 还需 USB WASAPI 端点经主机协商就绪。
/// 体感仅在主机请求后启用并按请求频率节流（accel m/s²、gyro deg/s）；失败/拔出/断线/失焦/退出均安全释放阻力并停传感器。
///
/// 开关（xboxEnabled / dualSenseEnabled）在构造时固定：先按实体设备类别过滤（Xbox / PlayStation），其余静默忽略。
/// mode（默认 GamepadMode.Auto）在构造时固定并为整场会话指定，不改实体过滤：
///   Auto        Xbox 类报 Xbox(1)、PS 类报 PS(2)；仅真实 DualSense/Edge 追加 0x0400 身份位；
///   Xbox360     全部报 Xbox(1)，去触摸能力/点击/触摸发送（兼容逻辑）；
///   DualShock4  全部报 PS(2)，不加身份位；
///   DualSense   全部报 PS(2)（会话层 gamepad=ds5 强制），仅真实 DualSense/Edge 追加 0x0400 身份位。
/// 任何模式都不伪造触摸/震动/PCM 等硬件能力；重连、Prepare、热插拔均按当前会话模式与实体真实身份重算并记录最终上报。
/// 所有日志只经 log 委托输出，委托异常不影响串流；任何 SDL/桥接异常都被捕获降级，不会抛给窗口。
/// </summary>
internal sealed class GamepadInput : IDisposable
{
    private readonly Action<string> _log;
    private readonly bool _xboxEnabled;
    private readonly bool _dualSenseEnabled;
    private readonly GamepadMode _mode;
    private GamepadRouter? _router;
    private bool _sdlInitialized;
    private bool _sdlFailed;
    private bool _disposed;
    private bool _tickErrorLogged;

    public GamepadInput(Action<string> log, bool xboxEnabled = true, bool dualSenseEnabled = true, GamepadMode mode = GamepadMode.Auto)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _xboxEnabled = xboxEnabled;
        _dualSenseEnabled = dualSenseEnabled;
        _mode = Enum.IsDefined(typeof(GamepadMode), mode) ? mode : GamepadMode.Auto;
    }

    /// <summary>
    /// 只读诊断：SDL3 手柄子系统是否初始化失败并被降级（true 表示手柄不可用，Prepare 返回 0 属失败）。
    /// 为 false 而 Prepare 返回 0 表示 SDL 正常但当前无可用设备（手动模式可保留偏好等待热插拔）。
    /// </summary>
    public bool SdlFailed => _sdlFailed;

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
            _router ??= new GamepadRouter(Log, _xboxEnabled, _dualSenseEnabled, _mode);
            int mask = _router.Prepare();
            Log($"[Gamepad] Prepare: 初始活动 mask=0x{mask:X}（xbox={_xboxEnabled} dualsense={_dualSenseEnabled} mode={_mode}）");
            return mask;
        }
        catch (Exception ex)
        {
            Log("[Gamepad] Prepare 异常，本次手柄不可用: " + ex.Message);
            try { _router?.Suspend(); } // 已打开的句柄/传感器/阻力/PCM 端点安全回收，不让半初始化状态残留
            catch (Exception cleanupEx) { Log("[Gamepad] Prepare 异常后的清理也失败: " + cleanupEx.Message); }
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
            _router ??= new GamepadRouter(Log, _xboxEnabled, _dualSenseEnabled, _mode);
            _router.Tick(focused);
            _tickErrorLogged = false;
        }
        catch (Exception ex)
        {
            // 任何异常都不影响串流：先兜底释放阻力/停传感器，再下个 Tick 恢复；日志限频。
            try { _router?.FailSafeReleaseAdvanced("Tick 异常"); }
            catch (Exception cleanupEx) { Log("[Gamepad] Tick 异常后的高级反馈清理失败: " + cleanupEx.Message); }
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

    /// <summary>
    /// 应用内 DualSense 震动自测：在【调用线程】上独立初始化并平衡释放 SDL（Init/Quit 引用计数只动自己那一份），
    /// 枚举首个 PlayStation 类手柄，真实调用 SDL_RumbleJoystick 下发约 400ms 中等强度双马达（low=high=0x8000）。
    /// 即使能力位 cap.rumble 缺失也直接尝试真实下发；返回中文结果会说明是否声明能力、SDL 是否接受及具体 SDL_GetError。
    /// “SDL 已接受”不等于手柄实际已震动（下发≠已震）。测试结束由 finally 保证停震并释放，不重复停震。
    /// 所有 SDL 调用（Init/Pump/Open/Rumble/Dispose/Quit）都留在同一调用线程：
    ///  * 有 SynchronizationContext（WinUI UI 线程）→ await Task.Delay(16).ConfigureAwait(true) 保持上下文，不阻塞 UI；
    ///  * 无上下文（控制台回归）→ 仅该分支同步 Thread.Sleep(16)，不切换线程。
    /// 不调用 GamepadBridge/MLC、不发主机事件；可在测试桩（已外部初始化 SDL 且挂载虚拟 PS5）中运行。
    /// </summary>
    public static async Task<string> TestDualSenseRumbleAsync()
    {
        const ushort level = 0x8000; // 中等强度（PS5 HIDAPI 驱动 >>8 → 128/255）
        const uint durationMs = 400;
        bool hasSyncContext = System.Threading.SynchronizationContext.Current is not null;
        SdlGamepad? pad = null;
        bool sdlInitialized = false;
        try
        {
            if (!Sdl3.Initialize(out string initError))
            {
                return "DualSense 震动测试：SDL 初始化失败：" + initError;
            }
            sdlInitialized = true;

            Sdl3.PumpAndUpdate();
            Sdl3.Enumerate(out uint[] ids);
            GamepadProbe? target = null;
            foreach (uint id in ids)
            {
                GamepadProbe probe = SdlGamepad.Probe(id);
                if (probe.Kind == GamepadKind.PlayStation)
                {
                    target = probe;
                    break;
                }
            }
            if (target is null)
            {
                return "DualSense 震动测试：未找到 DualSense/PlayStation 手柄。";
            }

            if (!SdlGamepad.TryOpen(target.Value, out pad, out string openError) || pad is null)
            {
                return $"DualSense 震动测试：打开手柄失败（{target.Value.Name}）：{openError}";
            }

            bool capabilityDeclared = pad.CapRumble;
            // 关键：不看能力位，直接真实调用 SDL_RumbleJoystick 双马达非零；能力位缺失也尝试，并保留 SDL 的具体错误。
            bool accepted = pad.RumbleDirect(level, level, durationMs);
            if (!accepted)
            {
                string sdlError = Sdl3.GetError();
                string reason = sdlError.Length > 0 ? sdlError : "（SDL 未提供错误信息）";
                if (!capabilityDeclared)
                {
                    return $"DualSense 震动测试：{pad.Name} 未声明双马达震动能力，直接调用 SDL_RumbleJoystick 被拒绝：{reason}";
                }
                return $"DualSense 震动测试：SDL 震动下发失败（{pad.Name}）：{reason}";
            }

            // 已被 SDL 接受：等待约 400ms；期间继续泵/更新 SDL（到期计时与异步输出报告），并检测设备是否断开。
            // 有同步上下文（WinUI UI 线程）用 await 保持在同一线程；无上下文（控制台回归）才走同步 Sleep，绝不切换线程。
            long start = Environment.TickCount64;
            while (Environment.TickCount64 - start < durationMs)
            {
                if (hasSyncContext)
                {
                    await Task.Delay(16).ConfigureAwait(true);
                }
                else
                {
                    System.Threading.Thread.Sleep(16);
                }
                Sdl3.PumpAndUpdate();
                if (!pad.IsConnected)
                {
                    string sdlError = Sdl3.GetError();
                    string reason = sdlError.Length > 0 ? sdlError : "（SDL 未提供错误信息）";
                    return $"DualSense 震动测试：{pad.Name} 测试期间断开。SDL 错误：{reason}";
                }
            }

            // 不在此显式停震：统一由 finally 停震（即使能力位缺失也强制发主马达 0）并释放，避免重复停震。
            if (!capabilityDeclared)
            {
                return $"DualSense 震动测试：{pad.Name} 未声明双马达震动能力；直接调用 SDL_RumbleJoystick 下发约 {durationMs}ms 仍被 SDL 接受。下发≠已震，请以手柄实际反应为准。";
            }
            return $"DualSense 震动测试：已向 {pad.Name} 下发约 {durationMs}ms 中等强度双马达震动（SDL 已接受）。下发≠已震，请以手柄实际反应为准。";
        }
        catch (Exception ex)
        {
            return "DualSense 震动测试异常：" + ex.Message;
        }
        finally
        {
            if (pad is not null)
            {
                try { pad.StopRumble(force: true); } catch { /* finally 停震尽力而为 */ }
                try { pad.Dispose(); } catch { /* 关闭本方法打开的句柄尽力而为 */ }
            }
            if (sdlInitialized)
            {
                try { Sdl3.Shutdown(); } catch { /* 引用计数平衡退出尽力而为 */ }
            }
        }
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
