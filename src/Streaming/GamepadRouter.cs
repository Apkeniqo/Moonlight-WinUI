using System;
using System.Collections.Generic;

namespace MoonlightWinUI;

/// <summary>
/// 多手柄路由：SDL 实例 → 稳定槽 0..3（最多 4 个）。按槽上报到达/状态/触摸，按槽消费反馈并驱动震动。
///  * hostMask 只记录已成功 Arrival 的槽位，Send/Arrival 都携带它；新槽先加位，拔出先清位且成功后才释放槽。
///  * 桥接失败保留状态下拍重试；异常由 GamepadInput.Tick 统一兜底，绝不影响串流。
///  * 失焦：输入中立（含摇杆居中）、触摸 CANCEL、停震；不撤 Arrival。重聚焦：立即重发真实状态并恢复最新震动。
///  * 未就绪/挂起：停震并清本地注册缓存；就绪后全部活动槽重新 Arrival 并重报。
/// 仅 UI 线程调用，无锁。
/// </summary>
internal sealed class GamepadRouter : IDisposable
{
    public const int MaxSlots = 4;
    private const int TouchDown = 1, TouchUp = 2, TouchMove = 3, TouchCancel = 4;
    private const int TouchUnsupportedRc = -5501; // 本会话主机不支持手柄触摸事件
    private const long EnumerateMs = 200;
    private static readonly byte[] ZeroTriggerPayload = new byte[GamepadAdvanced.DsEffectPayloadSize];

    private readonly Action<string> _log;
    private readonly bool[] _pendingTriggerRelease = new bool[MaxSlots]; // 释放阻力失败：继续重试，直到成功/设备移除
    private readonly bool[] _pendingSensorStop = new bool[MaxSlots];     // 关闭传感器失败：继续重试，直到成功/设备移除
    private readonly bool _xboxEnabled;
    private readonly bool _dualSenseEnabled;
    // 全会话固定的上报模式（构造时确定，重连/热插拔/Prepare 后保持）。不改变实体设备过滤（xboxEnabled/dualSenseEnabled）。
    private readonly GamepadMode _mode;
    private readonly Slot[] _slots = new Slot[MaxSlots];
    private readonly HashSet<uint> _ignored = new();        // 开关禁用/不支持/打开失败：拔出前不再尝试
    private readonly HashSet<uint> _capacityLogged = new(); // 槽满日志去重
    private int _hostMask;          // 原生/主机当前已知的活动槽位图（仅已成功 Arrival 的槽）
    private bool _wasConnected;
    private bool _disposed;
    private long _nowMs;
    private long _nextEnumerateMs;
    private bool _refreshFailLogged;
    private bool _sendExceptionLogged;
    private bool _slotExceptionLogged;
    private bool _pcmEnabled;          // 已向原生登记至少一个真实 DS5/Edge 端点并启用 PCM 输出
    private int _pcmAdvertiseMask;         // 最近一次轮询到的每槽就绪位图（低 4 位），仅真 DS5 身份有效时用于 caps 0x200
    private bool _pcmSyncFailLogged;
    private bool _pcmUpdateFailLogged;
    private bool _advancedDrainFailLogged;

    public GamepadRouter(Action<string> log, bool xboxEnabled, bool dualSenseEnabled, GamepadMode mode = GamepadMode.Auto)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _xboxEnabled = xboxEnabled;
        _dualSenseEnabled = dualSenseEnabled;
        _mode = Enum.IsDefined(typeof(GamepadMode), mode) ? mode : GamepadMode.Auto;
        for (int i = 0; i < _slots.Length; i++) _slots[i] = new Slot();
    }

    /// <summary>
    /// 按当前会话模式计算某实体设备最终上报的 type/buttons/caps 及是否追加 DualSense 身份位（仅 Auto/DualSense 且真实 DS5/Edge 为 true）。
    /// 触摸/震动仍来自真实属性，手动模式只切换虚拟类型与身份位，不伪造；
    /// ACCEL/GYRO/BATTERY/RGB_LED 是通用真实能力（任何支持设备都可通告）；PCM 0x200 仅真实 DS5/Edge + DS5 身份 + 本槽 advertise 就绪才加。
    /// </summary>
    private (int Type, int Buttons, int Caps, bool Identity) MapArrival(int index, SdlGamepad pad)
    {
        bool realDualSense = pad.IsDualSenseHardware;
        int type;
        if (_mode == GamepadMode.Auto)
        {
            type = pad.LimelightType; // Xbox 类=1，PS 类=2
        }
        else if (_mode == GamepadMode.Xbox360)
        {
            type = SdlGamepad.ControllerTypeXbox;
        }
        else
        {
            type = SdlGamepad.ControllerTypePlayStation; // DualShock4 / DualSense 手动：全部报 PS 类型；会话层 gamepad=ds5 强制走 DS5
        }

        // 身份位只属于真实 DualSense/Edge：Auto 与手动 DualSense 追加；Xbox360/DualShock4 不追加。
        bool identity = realDualSense && (_mode == GamepadMode.Auto || _mode == GamepadMode.DualSense);

        int buttons = pad.SupportedButtons;
        int caps = pad.Caps;
        if (_mode == GamepadMode.Xbox360)
        {
            // 去触控：触摸板能力位、触摸板点击位、后续 Send 点击位与全部 Touch 事件。
            caps &= ~SdlGamepad.CapFlagTouchpad;
            buttons &= ~SdlGamepad.FlagTouchpad;
        }
        if (identity)
        {
            caps |= SdlGamepad.CapFlagDualSenseIdentity; // 0x0400 身份位；PCM 0x0200 由下方条件单独决定
        }

        // 高级能力位全部按当前槽重新计算：通用位取自真实设备能力；PCM 仅在真实 DS5/Edge 身份有效且原生 advertise 位就绪时加入。
        // 清掉 pad.Caps 可能携带的原始高级位，避免非真实/未就绪时向主机虚报。
        bool pcmReady = GamepadAdvanced.PcmCapAllowed(realDualSense, identity, (_pcmAdvertiseMask & (1 << index)) != 0);
        int advanced = GamepadAdvanced.CapabilityCaps(
            GamepadAdvancedSdl.HasAccel(pad),
            GamepadAdvancedSdl.HasGyro(pad),
            GamepadAdvancedSdl.HasBattery(pad),
            GamepadAdvancedSdl.HasRgbLed(pad),
            pcmReady);
        caps = (caps & ~GamepadAdvanced.AllCapFlags) | advanced;
        return (type, buttons, caps, identity);
    }

    /// <summary>刷新设备、清上轮全部本地状态，返回初始活动槽位 mask（供串流启动位图）；不调用 Arrival/Send。</summary>
    public int Prepare()
    {
        if (_disposed) return 0;
        CloseAndResetAll("Prepare");
        _ignored.Clear();
        _capacityLogged.Clear();
        _refreshFailLogged = _sendExceptionLogged = _slotExceptionLogged = false;
        _advancedDrainFailLogged = false;
        Sdl3.PumpAndUpdate();
        EnumerateDevices();
        _nextEnumerateMs = Environment.TickCount64 + EnumerateMs;
        return ActiveMask();
    }

    public void Tick(bool focused)
    {
        if (_disposed) return;
        _nowMs = Environment.TickCount64;

        // 每拍廉价更新（无分配）。拔出用 GamepadConnected 即时检测；新设备枚举节流到 ~200ms，避免每拍分配数组。
        try
        {
            Sdl3.PumpAndUpdate();
            for (int i = 0; i < _slots.Length; i++)
                if (_slots[i].Pad is SdlGamepad p && !p.IsConnected) HandleDeviceLost(i);
            if (_nowMs >= _nextEnumerateMs)
            {
                _nextEnumerateMs = _nowMs + EnumerateMs;
                EnumerateDevices();
            }
            _refreshFailLogged = false;
        }
        catch (Exception ex) { LogOnce(ref _refreshFailLogged, "[Gamepad] 刷新设备异常: " + ex.Message); }

        // PCM 端点登记/探测不依赖 MLC 已连接：Prepare/枚举后即已启用并登记；这里每拍轮询可通告位变化。
        SyncPcmEndpoints();
        // 上一次释放阻力/停传感器若失败（设备异常/桥异常/失焦或停流），即使串流未就绪也继续安全清理，成功后撤销标记。
        RetrySafetyReleases();

        if (!IsBridgeReady())
        {
            _pcmAdvertiseMask = 0; // 未连接不保留可通告位；原生 hostNegotiated 清零，重连后重新读取。
            if (_wasConnected || _hostMask != 0)
            {
                ClearHostSession("串流未就绪/断开");
                if (_wasConnected) Log("[Gamepad] 串流未就绪：停震、清本地注册，待就绪后重报");
            }
            _wasConnected = false;
            return;
        }
        if (!_wasConnected)
        {
            // 新连接会话（含重连/挂起后恢复）：原生已清空，本地同步清注册并强制重报（PCM 槽位/启用状态保留给原生探测）。
            ClearHostSession("新会话开始前");
            _wasConnected = true;
        }

        try
        {
            SendRemovals();
            SendArrivals();
            _sendExceptionLogged = false;
        }
        catch (Exception ex)
        {
            // 桥接异常（如旧原生库缺导出）：本轮跳过、下拍重试，绝不传播到串流窗口。
            LogOnce(ref _sendExceptionLogged, "[Gamepad] 桥接发送异常，下个 Tick 重试: " + ex.Message);
            return;
        }

        for (int i = 0; i < _slots.Length; i++)
        {
            Slot s = _slots[i];
            SdlGamepad? pad = s.Pad;
            if (pad is null || !s.Announced)
            {
                // 无主/尚未成功到达的槽：丢弃迟到的高级反馈，防止换设备或新会话误用旧效果。
                DiscardAdvancedEvents(i);
                continue;
            }
            try
            {
                UpdateInput(i, s, pad, focused);
                UpdateTouch(i, s, pad, focused);
                UpdateFeedback(i, s, pad, focused);
                UpdateAdvanced(i, s, pad, focused);
                _slotExceptionLogged = false;
            }
            catch (Exception ex)
            {
                // 异常兜底：先安全释放阻力/停传感器，再记录；输入/震动已有旧逻辑保持可在下拍恢复。
                StopAdvancedForSlot(i, s, pad, "处理异常");
                LogOnce(ref _slotExceptionLogged, "[Gamepad] 读取/处理手柄异常，下个 Tick 重试: " + ex.Message);
            }
        }
    }

    /// <summary>挂起：停震、清按键并撤销注册（逐槽清位全零）、关闭 SDL 手柄并清空本地缓存供重连。发送失败只记日志。</summary>
    public void Suspend()
    {
        if (_disposed) return;
        try
        {
            for (int i = 0; i < _slots.Length; i++) _slots[i].Pad?.StopRumble();
            if (IsBridgeReady())
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    Slot s = _slots[i];
                    if (!s.Announced && !s.Removing) continue;
                    int newMask = _hostMask & ~(1 << i);
                    try
                    {
                        int rc = GamepadBridge.Send(i, newMask, 0, 0, 0, 0, 0, 0, 0);
                        if (rc == 0) _hostMask = newMask;
                        else Log($"[Gamepad] Suspend: slot {i} 撤销注册失败 rc={rc}（忽略）");
                    }
                    catch (Exception ex) { Log($"[Gamepad] Suspend: slot {i} 撤销注册异常（忽略）: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex) { Log("[Gamepad] Suspend 异常: " + ex.Message); }
        finally
        {
            CloseAndResetAll("Suspend/Dispose");
            _ignored.Clear();
            _capacityLogged.Clear();
            _nextEnumerateMs = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { Suspend(); }
        catch { /* Dispose 不抛出 */ }
        finally
        {
            _disposed = true;
            try
            {
                // 仅窗口 Dispose/应用退出：同步停止并回收 PCM WASAPI 线程/端点句柄（会话结束的 Suspend 只禁用，不 Shutdown）。
                GamepadBridge.ShutdownDs5Pcm();
                _pcmEnabled = false;
                _pcmAdvertiseMask = 0;
            }
            catch (Exception ex)
            {
                Log("[Gamepad] PCM 关闭释放异常（忽略）: " + ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ 设备枚举/热插拔

    private static bool IsBridgeReady()
    {
        try { return GamepadBridge.IsConnected; }
        catch { return false; }
    }

    /// <summary>枚举当前 SDL gamepad 列表：兜底移除已不在列表的设备，按顺序把新设备分配到最小空闲槽。</summary>
    private void EnumerateDevices()
    {
        Sdl3.Enumerate(out uint[] ids);
        if (_ignored.Count > 0) _ignored.RemoveWhere(id => Array.IndexOf(ids, id) < 0);
        if (_capacityLogged.Count > 0) _capacityLogged.RemoveWhere(id => Array.IndexOf(ids, id) < 0);
        for (int i = 0; i < _slots.Length; i++)
            if (_slots[i].Pad is SdlGamepad p && Array.IndexOf(ids, p.InstanceId) < 0) HandleDeviceLost(i);

        foreach (uint id in ids)
        {
            if (IsKnownInstance(id) || _ignored.Contains(id)) continue;
            GamepadProbe probe = SdlGamepad.Probe(id);
            if (probe.Kind == GamepadKind.Unsupported)
            {
                _ignored.Add(id);
                Log($"[Gamepad] 忽略不支持的设备 '{probe.Name}' (SDL type={probe.SdlType}, vendor=0x{probe.Vendor:X4})");
                continue;
            }
            bool enabled = probe.Kind == GamepadKind.Xbox ? _xboxEnabled : _dualSenseEnabled;
            if (!enabled)
            {
                _ignored.Add(id); // 设置中关闭的设备类型：静默忽略，不占槽、不上报
                continue;
            }
            int slot = FindFreeSlot();
            if (slot < 0)
            {
                if (_capacityLogged.Add(id)) Log($"[Gamepad] 4 个槽已满，忽略新设备 '{probe.Name}'（空出后自动重试）");
                continue;
            }
            if (!SdlGamepad.TryOpen(probe, out SdlGamepad? pad, out string error) || pad is null)
            {
                _ignored.Add(id);
                Log($"[Gamepad] 打开手柄失败 '{probe.Name}': {error}");
                continue;
            }
            Slot s = _slots[slot];
            s.ResetAll();
            _pendingTriggerRelease[slot] = false;
            _pendingSensorStop[slot] = false;
            s.Pad = pad;
            _capacityLogged.Remove(id);
            Log($"[Gamepad] slot {slot} 已连接: {pad.Name} kind={pad.Kind} sdlType={pad.SdlType} vendor=0x{pad.Vendor:X4} product=0x{pad.Product:X4} caps=0x{pad.Caps:X} buttons=0x{pad.SupportedButtons:X} touchFingers={pad.TouchFingers} mode={_mode} realDualSense={(pad.IsDualSenseHardware ? "true" : "false")}");
        }

        // 枚举后立即同步 PCM（可能在 MS_Start 之前）：有新真实 DS5/Edge 就尽早启用并登记路径；移除的槽也已注销。
        SyncPcmEndpoints();
    }

    private bool IsKnownInstance(uint id)
    {
        for (int i = 0; i < _slots.Length; i++) if (_slots[i].Pad?.InstanceId == id) return true;
        return false;
    }

    /// <summary>空闲槽：无设备且没有待发送移除通知的残留注册。</summary>
    private int FindFreeSlot()
    {
        for (int i = 0; i < _slots.Length; i++) if (_slots[i].Pad is null && !_slots[i].Removing) return i;
        return -1;
    }

    private void HandleDeviceLost(int index)
    {
        Slot s = _slots[index];
        SdlGamepad pad = s.Pad!;
        bool wasAnnounced = s.Announced;
        UnregisterPcmSlot(index, s, "设备断开");
        pad.StopRumble(); // 断开即停震
        StopAdvancedForSlot(index, s, pad, "设备断开"); // 尽快释放尚未随断开消失的阻力并停传感器
        _pendingTriggerRelease[index] = false;
        _pendingSensorStop[index] = false;
        pad.Dispose();
        LogRumbleStats(index, s, "设备断开");
        s.Pad = null;
        s.ClearSession();
        if (wasAnnounced)
        {
            // 主机仍认为该槽活跃：先发清位移除通知，成功后才释放槽（新设备接管同槽前必须清掉旧状态）。
            s.Announced = true;
            s.Removing = true;
        }
        Log($"[Gamepad] slot {index} 断开: {pad.Name}（已停震；{(wasAnnounced ? "待通知主机移除" : "未注册，直接释放槽")}）");
    }

    private int ActiveMask()
    {
        int mask = 0;
        for (int i = 0; i < _slots.Length; i++) if (_slots[i].Pad is not null) mask |= 1 << i;
        return mask;
    }

    // ------------------------------------------------------------------ 会话/注册

    /// <summary>停震并清空当前会话的注册/输入/触摸/震动状态（保留已打开的 Pad 句柄）。会话结束前输出一次震动统计。</summary>
    private void ClearHostSession(string reason)
    {
        // 普通断线/会话切换只清主机会话状态并释放阻力/传感器；PCM 槽位登记保持启用，由原生 hostNegotiated 控制是否可通告。
        for (int i = 0; i < _slots.Length; i++)
        {
            SdlGamepad? pad = _slots[i].Pad;
            if (pad is not null) StopAdvancedForSlot(i, _slots[i], pad, reason);
            pad?.StopRumble();
            LogRumbleStats(i, _slots[i], reason);
            _slots[i].ClearSession();
        }
        _hostMask = 0;
    }

    /// <summary>停震、关闭所有 SDL 手柄并清空全部本地状态（Prepare/Suspend/Dispose）。会话结束前输出一次震动统计。</summary>
    private void CloseAndResetAll(string reason)
    {
        ClearPcmAll(reason);
        for (int i = 0; i < _slots.Length; i++)
        {
            Slot s = _slots[i];
            if (s.Pad is SdlGamepad pad)
            {
                StopAdvancedForSlot(i, s, pad, reason);
                pad.StopRumble();
                pad.Dispose();
            }
            _pendingTriggerRelease[i] = false;
            _pendingSensorStop[i] = false;
            LogRumbleStats(i, s, reason);
            s.ResetAll();
        }
        _hostMask = 0;
        _wasConnected = false;
    }

    // ------------------------------------------------------------------ USB DS5 PCM 触觉端点（条件性 0x200）

    /// <summary>仅真实 DS5/Edge 且本会话采用 DS5 身份（Auto/DualSense）时才允许高级反馈与 PCM。</summary>
    private bool CanUseDs5Effects(SdlGamepad pad)
    {
        return pad.IsDualSenseHardware && (_mode == GamepadMode.Auto || _mode == GamepadMode.DualSense);
    }

    /// <summary>
    /// 在设备枚举后（含 Prepare、早于 MS_Start）及每个 Tick 同步 PCM 槽位：真实 DS5/Edge 且本会话为 Auto/DualSense 身份才登记
    /// SDL 设备路径。原生默认禁用，须先启用再登记，端点才会开始探测。能力通告只读主机已协商的 AdvertiseMask，不直接用物理 ready。
    /// </summary>
    private void SyncPcmEndpoints()
    {
        try
        {
            bool anyCandidate = false;
            for (int i = 0; i < _slots.Length; i++)
            {
                SdlGamepad? p = _slots[i].Pad;
                if (p is not null && CanUseDs5Effects(p) && !string.IsNullOrEmpty(GamepadAdvancedSdl.DevicePath(p)))
                {
                    anyCandidate = true;
                    break;
                }
            }

            // 必须先启用再登记槽位（早于 MS_Start），让 WASAPI/USB 端点探测与主机握手尽早开始；不等 IsConnected。
            if (anyCandidate && !_pcmEnabled)
            {
                GamepadBridge.SetDs5PcmEnabled(true);
                _pcmEnabled = true;
                _pcmSyncFailLogged = false;
                Log("[Gamepad] PCM 输出已启用（仅真实 DS5/Edge，等待主机协商与端点就绪）");
            }
            else if (!anyCandidate && _pcmEnabled)
            {
                DisablePcm("没有可登记的真实 DS5/Edge 端点");
            }

            for (int i = 0; i < _slots.Length; i++)
            {
                Slot s = _slots[i];
                SdlGamepad? pad = s.Pad;
                string path = pad is null ? string.Empty : GamepadAdvancedSdl.DevicePath(pad);
                bool eligible = pad is not null && CanUseDs5Effects(pad) && !string.IsNullOrEmpty(path);
                if (!eligible)
                {
                    if (s.PcmSlotRegistered) UnregisterPcmSlot(i, s, "设备离开或不再满足真实 DS5/Edge 身份条件");
                    continue;
                }

                if (!s.PcmSlotRegistered || !string.Equals(s.PcmDevicePath, path, StringComparison.Ordinal))
                {
                    if (s.PcmSlotRegistered) UnregisterPcmSlot(i, s, "设备路径变化");
                    GamepadBridge.SetDs5PcmSlot(i, path);
                    s.PcmSlotRegistered = true;
                    s.PcmDevicePath = path;
                    Log($"[Gamepad] slot {i} PCM 端点已登记（等待 USB WASAPI/主机协商）: {pad!.Name}");
                }
            }

            // 物理就绪但主机未协商支持时 AdvertiseMask 仍为 0；旧 DLL 也返回 0。仅变化时记日志，避免每 Tick 刷屏。
            int advertise = anyCandidate ? (GamepadBridge.Ds5PcmAdvertiseMask & 0x0F) : 0;
            if (advertise != _pcmAdvertiseMask)
            {
                Log($"[Gamepad] PCM 可通告位变化: 0x{_pcmAdvertiseMask:X}->0x{advertise:X}（仅真实 DS5/Edge 的 DS5 身份槽加入/撤下 caps 0x200）");
            }
            _pcmAdvertiseMask = advertise;
            _pcmSyncFailLogged = false;
        }
        catch (Exception ex)
        {
            _pcmAdvertiseMask = 0; // 出错时绝不通告 PCM；下拍重试同步。
            LogOnce(ref _pcmSyncFailLogged, "[Gamepad] PCM 端点同步异常（本次不宣称 PCM，手柄其它功能不受影响）: " + ex.Message);
        }
    }

    private void UnregisterPcmSlot(int index, Slot s, string reason)
    {
        if (!s.PcmSlotRegistered)
        {
            return;
        }

        try
        {
            GamepadBridge.SetDs5PcmSlot(index, null);
            Log($"[Gamepad] slot {index} PCM 端点已注销（{reason}）");
        }
        catch (Exception ex)
        {
            Log($"[Gamepad] slot {index} PCM 端点注销异常（忽略；停用时由全局关闭兜底）: {ex.Message}");
        }
        finally
        {
            s.PcmSlotRegistered = false;
            s.PcmDevicePath = null;
            _pcmAdvertiseMask &= ~(1 << index);
        }
    }

    private void DisablePcm(string reason)
    {
        _pcmAdvertiseMask = 0;
        if (!_pcmEnabled)
        {
            return;
        }

        try
        {
            GamepadBridge.SetDs5PcmEnabled(false);
            _pcmEnabled = false;
            _pcmUpdateFailLogged = false;
            Log($"[Gamepad] PCM 输出已停用（{reason}）");
        }
        catch (Exception ex)
        {
            // 保留 _pcmEnabled=true，下个 Tick/Dispose 重试停用；宁可重复关闭也不遗漏释放端点。
            LogOnce(ref _pcmUpdateFailLogged, "[Gamepad] PCM 停用异常（下拍重试）: " + ex.Message);
        }
    }

    /// <summary>释放全部 PCM 槽位并停用输出（Suspend/Prepare/停流/断开/Dispose）；每步独立降级，不影响其它手柄功能。</summary>
    private void ClearPcmAll(string reason)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].PcmSlotRegistered) UnregisterPcmSlot(i, _slots[i], reason);
        }
        _pcmAdvertiseMask = 0;
        DisablePcm(reason);
    }

    /// <summary>
    /// 会话结束统计：只要该槽本会话已 Arrival（Announced）或有任何震动活动，就明确输出一条（即使 RX/TX 全为 0）。
    /// 完全无反馈的排查最依赖这条：Announced 且有设备但 RX=0 会直接体现在统计行里。每槽每会话结束仅一条，不每帧。
    /// </summary>
    private void LogRumbleStats(int index, Slot s, string reason)
    {
        bool hadActivity = s.RumbleRxCount > 0 || s.RumbleTxCount > 0 || s.RumbleFailCount > 0
            || s.RumbleNoCapCount > 0 || s.RumbleUnfocusStops > 0;
        bool announced = s.Announced || s.Removing;
        if (!announced && !hadActivity)
        {
            return;
        }
        Log($"[Gamepad] slot {index} 震动统计（{reason}）：Announced={(announced ? 1 : 0)} RX={s.RumbleRxCount} TX成功={s.RumbleTxCount} TX失败={s.RumbleFailCount} 无能力={s.RumbleNoCapCount} 失焦停震={s.RumbleUnfocusStops} 目标=({s.Target[0]},{s.Target[1]},{s.Target[2]},{s.Target[3]})");
    }

    private void SendRemovals()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            Slot s = _slots[i];
            if (!s.Removing || s.Pad is not null) continue;
            int newMask = _hostMask & ~(1 << i);
            int rc = GamepadBridge.Send(i, newMask, 0, 0, 0, 0, 0, 0, 0);
            if (rc == 0)
            {
                _hostMask = newMask;
                s.ClearSession();
                Log($"[Gamepad] slot {i} 已通知主机移除，mask=0x{newMask:X}，槽位释放");
            }
            else LogOnce(ref s.RemoveFailLogged, $"[Gamepad] slot {i} 移除通知失败 rc={rc}，下个 Tick 重试（槽位暂不分配）");
        }
    }

    private void SendArrivals()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            Slot s = _slots[i];
            SdlGamepad? pad = s.Pad;
            if (pad is null || s.Removing) continue;

            // 按会话模式与实体设备身份计算最终上报（每次 Arrival 均重新计算：热插拔/重连/换槽设备都套用同一会话模式与各自真实身份）。
            // PCM 基础能力只在原生 WASAPI 就绪位显示后才加入；其异步变化通过同名槽重新 Arrival 增删 0x200。
            var mapped = MapArrival(i, pad);
            bool realDualSense = pad.IsDualSenseHardware;
            int arrivalType = mapped.Type;
            int arrivalButtons = mapped.Buttons;
            int arrivalCaps = mapped.Caps;

            if (s.Announced)
            {
                if (s.AnnouncedType == arrivalType && s.AnnouncedButtons == arrivalButtons && s.AnnouncedCaps == arrivalCaps)
                {
                    s.ArrivalUpdateFailLogged = false;
                    continue;
                }

                // 仅能力通告变化（当前唯一动态位是 PCM 0x200）：同槽、同 active mask 更新 Arrival，不清输入/震动/触摸注册。
                int updateRc = GamepadBridge.Arrival(i, _hostMask, arrivalType, arrivalButtons, arrivalCaps);
                if (updateRc == 0)
                {
                    int oldCaps = s.AnnouncedCaps;
                    s.AnnouncedType = arrivalType;
                    s.AnnouncedButtons = arrivalButtons;
                    s.AnnouncedCaps = arrivalCaps;
                    s.ArrivalUpdateFailLogged = false;
                    s.BatterySentValid = false; // 能力通告更新后（尤其电量位首次发布）重发一次当前电池状态
                    s.HasSent = false; // 主机可能按新到达重置了状态：下一拍重发当前输入与按下的触摸指针
                    s.SentMask = 0;
                    s.TouchConfirmed[0] = default;
                    s.TouchConfirmed[1] = default;
                    Log($"[Gamepad] slot {i} Arrival 更新: mask=0x{_hostMask:X} mode={_mode} realDualSense={(realDualSense ? "true" : "false")} identity={(mapped.Identity ? "true" : "false")} type={arrivalType} buttons=0x{arrivalButtons:X} caps=0x{oldCaps:X}->0x{arrivalCaps:X}");
                }
                else LogOnce(ref s.ArrivalUpdateFailLogged, $"[Gamepad] slot {i} Arrival 更新失败 rc={updateRc}，下个 Tick 重试（保留旧通告）");
                continue;
            }

            int newMask = _hostMask | (1 << i);
            int rc = GamepadBridge.Arrival(i, newMask, arrivalType, arrivalButtons, arrivalCaps);
            if (rc == 0)
            {
                _hostMask = newMask;
                s.Announced = true;
                s.Removing = false;
                s.AnnouncedType = arrivalType;
                s.AnnouncedButtons = arrivalButtons;
                s.AnnouncedCaps = arrivalCaps;
                s.HasSent = false;
                s.SentMask = 0;
                if (s.ArrivalFailLogged)
                {
                    s.ArrivalFailLogged = false;
                    Log($"[Gamepad] slot {i} Arrival 已恢复");
                }
                // 记录：会话模式、实际识别（真实 DualSense/Edge?）与最终上报 type/buttons/caps（含身份位结果）。
                Log($"[Gamepad] slot {i} Arrival: mask=0x{newMask:X} mode={_mode} realDualSense={(realDualSense ? "true" : "false")} identity={(mapped.Identity ? "true" : "false")} type={arrivalType} buttons=0x{arrivalButtons:X} caps=0x{arrivalCaps:X}");
            }
            else LogOnce(ref s.ArrivalFailLogged, $"[Gamepad] slot {i} Arrival 失败 rc={rc}，下个 Tick 重试");
        }
    }

    // ------------------------------------------------------------------ 输入状态

    private void UpdateInput(int index, Slot s, SdlGamepad pad, bool focused)
    {
        pad.ReadState(out int buttons, out int lt, out int rt, out int lx, out int ly, out int rx, out int ry);
        if (_mode == GamepadMode.Xbox360) buttons &= ~SdlGamepad.FlagTouchpad; // Xbox360 手动模式：去触控，过滤触摸板点击
        if (!focused) buttons = lt = rt = lx = ly = rx = ry = 0; // 失焦中立（摇杆居中）

        bool changed = !s.HasSent || s.SentMask != _hostMask
            || s.Sent[0] != buttons || s.Sent[1] != lt || s.Sent[2] != rt || s.Sent[3] != lx
            || s.Sent[4] != ly || s.Sent[5] != rx || s.Sent[6] != ry;
        if (!changed) return;

        int rc = GamepadBridge.Send(index, _hostMask, buttons, lt, rt, lx, ly, rx, ry);
        if (rc == 0)
        {
            s.Sent[0] = buttons; s.Sent[1] = lt; s.Sent[2] = rt; s.Sent[3] = lx;
            s.Sent[4] = ly; s.Sent[5] = rx; s.Sent[6] = ry;
            s.SentMask = _hostMask;
            s.HasSent = true;
            if (s.SendFailLogged)
            {
                s.SendFailLogged = false;
                Log($"[Gamepad] slot {index} 状态发送已恢复");
            }
        }
        else LogOnce(ref s.SendFailLogged, $"[Gamepad] slot {index} 状态发送失败 rc={rc}，下个 Tick 重试");
    }

    // ------------------------------------------------------------------ 触摸板（DualSense 最多双指）
    // 每指只保留“主机已确认状态”，每拍用当前样本与它比较生成 DOWN/MOVE/UP；失焦对仍确认按下的手指发 CANCEL。
    // 失败不推进确认状态，下拍直接按最新样本重试（无事件队列）。返回 -5501（本会话不支持）后本槽不再调用 Touch，
    // 防每拍重试；重连/Prepare/Suspend/重新分配槽时复位。

    private void UpdateTouch(int index, Slot s, SdlGamepad pad, bool focused)
    {
        // Xbox360 手动模式去触控：主机侧按 Xbox 类手柄处理，完全不上报触摸（也不发 CANCEL/不进入 -5501 流程）。
        // 其它模式保留真实设备触摸：是否真有触摸由 pad.TouchFingers（SDL 真实能力）决定，不伪造。
        if (_mode == GamepadMode.Xbox360) return;
        if (s.TouchUnsupported || pad.TouchFingers <= 0) return;
        int fingers = Math.Min(pad.TouchFingers, 2);
        for (int f = 0; f < fingers; f++)
        {
            TouchState confirmed = s.TouchConfirmed[f];
            int kind;
            float x, y, pressure;
            if (!focused)
            {
                if (!confirmed.Down) continue;
                kind = TouchCancel;
                x = confirmed.X;
                y = confirmed.Y;
                pressure = 0f;
            }
            else
            {
                if (!pad.TryReadTouch(f, out GamepadTouchSample t)) continue;
                if (t.Down)
                {
                    if (!confirmed.Down) kind = TouchDown;
                    else if (t.X != confirmed.X || t.Y != confirmed.Y || t.Pressure != confirmed.Pressure) kind = TouchMove;
                    else continue; // 与已确认状态一致，不重复上报
                    x = t.X; y = t.Y; pressure = t.Pressure;
                }
                else
                {
                    if (!confirmed.Down) continue;
                    kind = TouchUp;
                    x = t.X; y = t.Y; pressure = t.Pressure;
                }
            }

            int rc = GamepadBridge.Touch(index, kind, f, x, y, pressure);
            if (rc == 0)
            {
                bool down = kind == TouchDown || kind == TouchMove;
                s.TouchConfirmed[f] = new TouchState(down, x, y, down ? pressure : 0f);
                if (s.TouchFailLogged)
                {
                    s.TouchFailLogged = false;
                    Log($"[Gamepad] slot {index} 触摸发送已恢复");
                }
            }
            else if (rc == TouchUnsupportedRc)
            {
                s.TouchUnsupported = true;
                Log($"[Gamepad] slot {index} 主机不支持手柄触摸事件（{TouchUnsupportedRc}），本会话停止上报触摸");
                return;
            }
            else LogOnce(ref s.TouchFailLogged, $"[Gamepad] slot {index} 触摸发送失败 rc={rc}，下个 Tick 按最新样本重试");
        }
    }

    // ------------------------------------------------------------------ 震动反馈（每槽双马达 + 扳机）

    private void UpdateFeedback(int index, Slot s, SdlGamepad pad, bool focused)
    {
        if (GamepadBridge.TakeFeedback(index, out int low, out int high, out int left, out int right))
        {
            s.Target[0] = Math.Clamp(low, 0, 65535);
            s.Target[1] = Math.Clamp(high, 0, 65535);
            s.Target[2] = Math.Clamp(left, 0, 65535);
            s.Target[3] = Math.Clamp(right, 0, 65535);

            // 诊断：首次收到非零反馈打一条 “Rumble RX”（每槽每会话一次）；失焦期间仍消费，非零也计 RX（缓存但不施加）。
            bool rxNonZero = (s.Target[0] | s.Target[1] | s.Target[2] | s.Target[3]) != 0;
            if (rxNonZero)
            {
                s.RumbleRxCount++;
                if (!s.RumbleRxLogged)
                {
                    s.RumbleRxLogged = true;
                    Log($"[Gamepad] slot {index} Rumble RX 首次收到非零主机反馈: low={s.Target[0]} high={s.Target[1]} left={s.Target[2]} right={s.Target[3]}");
                }
                if (!pad.CapRumble && !pad.CapTriggerRumble)
                {
                    s.RumbleNoCapCount++;
                    if (!s.RumbleNoCapLogged)
                    {
                        s.RumbleNoCapLogged = true;
                        Log($"[Gamepad] slot {index} 无震动能力：主机反馈无法下发（设备={pad.Name}, caps=0x{pad.Caps:X}, low={s.Target[0]} high={s.Target[1]} left={s.Target[2]} right={s.Target[3]}）");
                    }
                }
                else if (!pad.CapTriggerRumble && (s.Target[2] != 0 || s.Target[3] != 0) && !s.RumbleTriggerNoCapLogged)
                {
                    s.RumbleTriggerNoCapLogged = true;
                    Log($"[Gamepad] slot {index} 无扳机震动能力：忽略扳机反馈 left={s.Target[2]} right={s.Target[3]}（设备={pad.Name}）");
                }
            }
            s.RumbleDirty = true;
            s.RumbleForce = true; // 主机更新立即重发（同值时 SDL 只延长到期时间）
        }
        if (!focused)
        {
            bool activeTarget = (s.Target[0] | s.Target[1] | s.Target[2] | s.Target[3]) != 0;
            bool applied = !s.AppliedValid || (s.Applied[0] | s.Applied[1] | s.Applied[2] | s.Applied[3]) != 0;
            if ((activeTarget || applied) && !s.RumbleUnfocusLogged)
            {
                s.RumbleUnfocusLogged = true;
                s.RumbleUnfocusStops++;
                Log($"[Gamepad] slot {index} 失焦：停震并暂停下发（目标 low={s.Target[0]} high={s.Target[1]} left={s.Target[2]} right={s.Target[3]}）");
            }
            StopRumble(s, pad);
            return;
        }
        s.RumbleUnfocusLogged = false;
        bool anyTarget = (s.Target[0] | s.Target[1] | s.Target[2] | s.Target[3]) != 0;
        bool dueRefresh = anyTarget && (_nowMs - s.LastRumbleMs >= SdlGamepad.RumbleRefreshMs);
        if (s.RumbleDirty || dueRefresh) ApplyRumble(index, s, pad, s.RumbleForce || dueRefresh);
    }

    private void StopRumble(Slot s, SdlGamepad pad)
    {
        bool anyTarget = (s.Target[0] | s.Target[1] | s.Target[2] | s.Target[3]) != 0;
        bool appliedAny = !s.AppliedValid || (s.Applied[0] | s.Applied[1] | s.Applied[2] | s.Applied[3]) != 0;
        if (!appliedAny)
        {
            // 物理上已静止：仅记录“重聚焦后按最新目标恢复”。
            s.RumbleDirty = anyTarget;
            s.RumbleForce = false;
            return;
        }
        bool ok = true;
        if (pad.CapRumble) ok &= pad.Rumble(0, 0);
        if (pad.CapTriggerRumble) ok &= pad.RumbleTriggers(0, 0);
        if (!ok)
        {
            LogOnce(ref s.RumbleFailLogged, "[Gamepad] 失焦停震失败，下个 Tick 重试");
            return;
        }
        Array.Clear(s.Applied);
        s.AppliedValid = true;
        s.LastRumbleMs = 0;
        s.RumbleDirty = anyTarget; // 失焦期间主机若更新了非零目标，重聚焦后立即恢复
        s.RumbleForce = false;
        s.RumbleFailLogged = false;
    }

    /// <param name="force">主机有更新或到达 500ms 刷新周期：即使数值未变也调用以续期（SDL 会忽略相同强度的驱动回调）。</param>
    private void ApplyRumble(int index, Slot s, SdlGamepad pad, bool force)
    {
        int low = s.Target[0], high = s.Target[1], left = s.Target[2], right = s.Target[3];
        bool ok = true, sentAny = false, txAcceptedNonZero = false;
        if (pad.CapRumble && (!s.AppliedValid || s.Applied[0] != low || s.Applied[1] != high || force))
        {
            bool channelOk = pad.Rumble((ushort)low, (ushort)high);
            ok &= channelOk;
            sentAny = true;
            if (channelOk && (low | high) != 0) txAcceptedNonZero = true;
        }
        if (pad.CapTriggerRumble && (!s.AppliedValid || s.Applied[2] != left || s.Applied[3] != right || force))
        {
            bool channelOk = pad.RumbleTriggers((ushort)left, (ushort)right);
            ok &= channelOk;
            sentAny = true;
            if (channelOk && (left | right) != 0) txAcceptedNonZero = true;
        }
        if (txAcceptedNonZero)
        {
            // 诊断：首个“真实支持通道 + 非零目标 + SDL 接受”的 apply 打一条 “Rumble TX”（每槽每会话一次）。
            s.RumbleTxCount++;
            if (!s.RumbleTxLogged)
            {
                s.RumbleTxLogged = true;
                Log($"[Gamepad] slot {index} Rumble TX 首次 SDL 下发成功: low={low} high={high} left={left} right={right}");
            }
        }
        if (!ok)
        {
            s.RumbleFailCount++;
            string sdlError = Sdl3.GetError();
            LogOnce(ref s.RumbleFailLogged, $"[Gamepad] slot {index} Rumble TX 失败: low={low} high={high} left={left} right={right} SDL 错误：{(sdlError.Length > 0 ? sdlError : "（空）")}");
            return;
        }
        // 无能力的通道不发送也不记录；主机下发的该分量被忽略，不会每拍空转。
        if (pad.CapRumble) { s.Applied[0] = low; s.Applied[1] = high; }
        if (pad.CapTriggerRumble) { s.Applied[2] = left; s.Applied[3] = right; }
        s.AppliedValid = true;
        s.RumbleDirty = false;
        s.RumbleForce = false;
        if (sentAny) s.LastRumbleMs = _nowMs;
        if (s.RumbleFailLogged)
        {
            s.RumbleFailLogged = false;
            if (sentAny) Log($"[Gamepad] slot {index} 震动下发已恢复");
        }
    }

    // ------------------------------------------------------------------ 高级反馈（按槽真实能力；DS5 物理效果只给真实 DS5/Edge 身份）

    private void UpdateAdvanced(int index, Slot s, SdlGamepad pad, bool focused)
    {
        UpdateAdaptiveTriggers(index, s, pad, focused);
        UpdateControllerLed(index, s, pad);
        UpdateMotion(index, s, pad, focused);
        UpdateBattery(index, s, pad);
    }

    /// <summary>丢弃无主/未到达槽的迟到反馈（含触觉效果、LED、体感请求），避免换设备或新会话误用旧状态。</summary>
    private void DiscardAdvancedEvents(int index)
    {
        try
        {
            while (GamepadBridge.TryTakeAdaptiveTriggers(index, out _, out _, out _, out _, out _)) { }
            GamepadBridge.TryTakeControllerLed(index, out _, out _, out _);
            while (GamepadBridge.TryTakeMotionRequest(index, out _, out _)) { }
        }
        catch (Exception ex)
        {
            LogOnce(ref _advancedDrainFailLogged, "[Gamepad] 丢弃迟到的高级反馈异常（忽略）: " + ex.Message);
        }
    }

    // ---- 自适应扳机：只真实 DS5/Edge + DS5 身份 + SDL 效果能力 ----

    private void UpdateAdaptiveTriggers(int index, Slot s, SdlGamepad pad, bool focused)
    {
        bool canApply = CanUseDs5Effects(pad) && pad.CapAdaptiveTriggers;
        try
        {
            while (GamepadBridge.TryTakeAdaptiveTriggers(index, out byte changed, out byte typeLeft, out byte typeRight,
                       out byte[] left, out byte[] right))
            {
                if (!canApply || GamepadAdvanced.TriggerChangeFlags(changed) == 0)
                {
                    continue; // 非真实 DS5/Edge 或非 DS5 身份模式：绝不下发 DS5 效果
                }

                // nav 已按 host flags 合并：types/payloads 是该槽当前完整状态；两侧一起保存，重聚焦/重试时整体重放。
                s.TriggerTypeLeft = typeLeft;
                s.TriggerTypeRight = typeRight;
                Array.Clear(s.TriggerLeft);
                Array.Clear(s.TriggerRight);
                if (left is not null) Array.Copy(left, s.TriggerLeft, Math.Min(left.Length, s.TriggerLeft.Length));
                if (right is not null) Array.Copy(right, s.TriggerRight, Math.Min(right.Length, s.TriggerRight.Length));
                s.TriggerDirty = true;
                s.TriggerFailLogged = false;
            }
        }
        catch (Exception ex)
        {
            if (canApply && s.TriggerHardwareActive)
            {
                ClearHardwareTriggers(index, s, pad, "读取自适应扳机反馈异常");
            }
            // 放弃旧期望；若释放失败，下一拍按全零期望重试（HardwareActive 仍为 true 时由清理路径兜底重试）。
            s.TriggerTypeLeft = s.TriggerTypeRight = 0;
            Array.Clear(s.TriggerLeft);
            Array.Clear(s.TriggerRight);
            s.TriggerDirty = s.TriggerHardwareActive;
            LogOnce(ref _advancedDrainFailLogged, $"[Gamepad] slot {index} 读取自适应扳机反馈异常，已清除期望并尝试释放: {ex.Message}");
            return;
        }

        if (!canApply) return;

        bool desiredActive = GamepadAdvanced.TriggerStateNonZero(s.TriggerTypeLeft, s.TriggerTypeRight, s.TriggerLeft, s.TriggerRight);
        if (!focused)
        {
            if (s.TriggerHardwareActive)
            {
                ClearHardwareTriggers(index, s, pad, "失焦");
                if (!s.TriggerHardwareActive)
                {
                    // 硬件已归零；失焦期间保留主机最新期望，重聚焦才重新施加。
                    s.TriggerDirty = desiredActive;
                }
            }
            else if (s.TriggerDirty && !desiredActive)
            {
                s.TriggerDirty = false;
            }
            return;
        }

        if (!s.TriggerDirty) return;
        if (!desiredActive && !s.TriggerHardwareActive)
        {
            s.TriggerDirty = false; // 物理上已无阻力且主机要求全零：无需额外下发
            return;
        }

        ApplyTriggerState(index, s, pad, desiredActive);
    }

    /// <summary>把当前完整期望态（两侧）写入真实 DS5/Edge；type=0 由 SdlGamepad 规范化为 OFF(0x05)+全零。</summary>
    private bool ApplyTriggerState(int index, Slot s, SdlGamepad pad, bool desiredActive)
    {
        bool ok = false;
        try
        {
            ok = GamepadAdvancedSdl.SetAdaptiveTriggers(pad, GamepadAdvanced.DsEffectBothTriggers,
                s.TriggerTypeLeft, s.TriggerTypeRight, s.TriggerLeft, s.TriggerRight);
        }
        catch (Exception ex)
        {
            s.TriggerHardwareActive = s.TriggerHardwareActive || desiredActive;
            LogOnce(ref s.TriggerFailLogged, $"[Gamepad] slot {index} 自适应扳机下发异常（保留期望下拍重试）: {ex.Message}");
            return false;
        }

        if (ok)
        {
            s.TriggerDirty = false;
            s.TriggerHardwareActive = desiredActive;
            s.TriggerFailLogged = false;
            if (desiredActive && !s.TriggerTxLogged)
            {
                s.TriggerTxLogged = true;
                Log($"[Gamepad] slot {index} 自适应扳机已下发: flags=0x{GamepadAdvanced.DsEffectBothTriggers:X2} typeLeft={s.TriggerTypeLeft} typeRight={s.TriggerTypeRight}");
            }
            return true;
        }

        // 调用失败也可能已部分写入：保守标记硬件可能仍有效，后续清理必须尝试释放。
        s.TriggerHardwareActive = s.TriggerHardwareActive || desiredActive;
        LogOnce(ref s.TriggerFailLogged, $"[Gamepad] slot {index} 自适应扳机下发失败（保留期望下拍重试）");
        return false;
    }

    /// <summary>向两侧发送 OFF(0x05)+全零阻力释放；失败记录待重试标记，绝不抛出到串口/窗口。</summary>
    private bool ClearHardwareTriggers(int index, Slot s, SdlGamepad pad, string reason)
    {
        bool ok = false;
        try
        {
            ok = GamepadAdvancedSdl.SetAdaptiveTriggers(pad, GamepadAdvanced.DsEffectBothTriggers, 0, 0,
                ZeroTriggerPayload, ZeroTriggerPayload);
        }
        catch (Exception ex)
        {
            s.TriggerHardwareActive = true;
            _pendingTriggerRelease[index] = true;
            LogOnce(ref s.TriggerFailLogged, $"[Gamepad] slot {index} 自适应扳机释放异常（{reason}，将重试）: {ex.Message}");
            return false;
        }

        if (ok)
        {
            s.TriggerHardwareActive = false;
            s.TriggerFailLogged = false;
            _pendingTriggerRelease[index] = false;
            return true;
        }

        s.TriggerHardwareActive = true;
        _pendingTriggerRelease[index] = true;
        LogOnce(ref s.TriggerFailLogged, $"[Gamepad] slot {index} 自适应扳机释放失败（{reason}，将重试）");
        return false;
    }

    // ---- RGB LED（真实支持灯光的设备，按槽最新 RGB） ----

    private void UpdateControllerLed(int index, Slot s, SdlGamepad pad)
    {
        try
        {
            if (!GamepadBridge.TryTakeControllerLed(index, out byte r, out byte g, out byte b)) return;
            if (!pad.CapRgbLed) return; // 无真实灯光能力：忽略，不调用 SDL、不虚报

            bool ok = false;
            try { ok = GamepadAdvancedSdl.SetLed(pad, r, g, b); }
            catch (Exception ex)
            {
                LogOnce(ref s.LedFailLogged, $"[Gamepad] slot {index} LED 下发异常（忽略）: {ex.Message}");
                return;
            }
            if (ok)
            {
                s.LedFailLogged = false;
            }
            else
            {
                string error = Sdl3.GetError();
                LogOnce(ref s.LedFailLogged, $"[Gamepad] slot {index} LED 下发失败（忽略）: {(error.Length > 0 ? error : "（空）")}");
            }
        }
        catch (Exception ex)
        {
            LogOnce(ref s.LedFailLogged, $"[Gamepad] slot {index} LED 反馈读取异常（忽略）: {ex.Message}");
        }
    }

    // ---- 体感：主机显式请求才启用；按请求频率节流；accel m/s²，gyro rad/s→deg/s ----

    private void UpdateMotion(int index, Slot s, SdlGamepad pad, bool focused)
    {
        try
        {
            while (GamepadBridge.TryTakeMotionRequest(index, out byte motionType, out ushort reportRateHz))
            {
                if (motionType == GamepadAdvanced.MotionTypeAccel)
                {
                    bool supported = pad.CapAccel;
                    s.AccelHz = supported && reportRateHz > 0 ? reportRateHz : (ushort)0;
                    s.AccelSchedule.Reset();
                    s.AccelFailLogged = false;
                    if (!supported && reportRateHz > 0)
                    {
                        LogOnce(ref s.AccelEnableFailLogged, $"[Gamepad] slot {index} 忽略加速度计请求：设备未声明真实能力");
                    }
                    else
                    {
                        Log($"[Gamepad] slot {index} 主机体感请求 accel: {s.AccelHz}Hz");
                    }
                }
                else if (motionType == GamepadAdvanced.MotionTypeGyro)
                {
                    bool supported = pad.CapGyro;
                    s.GyroHz = supported && reportRateHz > 0 ? reportRateHz : (ushort)0;
                    s.GyroSchedule.Reset();
                    s.GyroFailLogged = false;
                    if (!supported && reportRateHz > 0)
                    {
                        LogOnce(ref s.GyroEnableFailLogged, $"[Gamepad] slot {index} 忽略陀螺仪请求：设备未声明真实能力");
                    }
                    else
                    {
                        Log($"[Gamepad] slot {index} 主机体感请求 gyro: {s.GyroHz}Hz");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            FailStopMotion(index, s, pad, "读取体感请求异常: " + ex.Message);
            return;
        }

        if (!focused)
        {
            // 失焦必须停止传感器上报，但保留主机请求速率，重聚焦时按原速率/最新速率重新启用。
            s.AccelSchedule.Reset();
            s.GyroSchedule.Reset();
            if (s.AccelSensorOn || s.GyroSensorOn || s.SensorsNeedReconcile || _pendingSensorStop[index])
            {
                TryDisableAllSensors(index, s, pad, "失焦");
            }
            return;
        }

        if (!ApplySensorStates(index, s, pad))
        {
            return; // 启用/重配失败已 fail-stop 并清除相关请求，绝不读取/上报半启用状态
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long frequency = System.Diagnostics.Stopwatch.Frequency;

        if (s.AccelHz > 0 && s.AccelSensorOn && s.AccelSchedule.TryConsume(now, frequency, s.AccelHz))
        {
            bool ok;
            float x, y, z;
            try { ok = GamepadAdvancedSdl.ReadAccel(pad, out x, out y, out z); }
            catch (Exception ex)
            {
                FailStopMotion(index, s, pad, "读取加速度计异常: " + ex.Message);
                return;
            }

            if (!ok)
            {
                LogOnce(ref s.AccelFailLogged, $"[Gamepad] slot {index} 加速度计读取失败（下个周期重试）");
            }
            else if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            {
                LogOnce(ref s.AccelFailLogged, $"[Gamepad] slot {index} 加速度计返回非有限值，丢弃本帧");
            }
            else
            {
                HandleMotionSendResult(index, s, pad, GamepadAdvanced.MotionTypeAccel,
                    GamepadBridge.SendControllerMotion(index, GamepadAdvanced.MotionTypeAccel, x, y, z));
            }
        }

        if (s.GyroHz > 0 && s.GyroSensorOn && s.GyroSchedule.TryConsume(now, frequency, s.GyroHz))
        {
            bool ok;
            float rx, ry, rz;
            try { ok = GamepadAdvancedSdl.ReadGyro(pad, out rx, out ry, out rz); }
            catch (Exception ex)
            {
                FailStopMotion(index, s, pad, "读取陀螺仪异常: " + ex.Message);
                return;
            }

            if (!ok)
            {
                LogOnce(ref s.GyroFailLogged, $"[Gamepad] slot {index} 陀螺仪读取失败（下个周期重试）");
            }
            else
            {
                // SDL 陀螺仪原始单位 rad/s；Limelight 协议要求 deg/s（accel 本身已是 m/s²，直接上报）。
                float x = GamepadAdvanced.GyroRadiansToDegrees(rx);
                float y = GamepadAdvanced.GyroRadiansToDegrees(ry);
                float z = GamepadAdvanced.GyroRadiansToDegrees(rz);
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                {
                    LogOnce(ref s.GyroFailLogged, $"[Gamepad] slot {index} 陀螺仪换算后非有限值，丢弃本帧");
                }
                else
                {
                    HandleMotionSendResult(index, s, pad, GamepadAdvanced.MotionTypeGyro,
                        GamepadBridge.SendControllerMotion(index, GamepadAdvanced.MotionTypeGyro, x, y, z));
                }
            }
        }
    }

    /// <summary>按主机最新速率请求对齐真实 SDL 传感器开关；失败 fail-stop：清除请求、尝试关闭，失败标记安全重试。</summary>
    private bool ApplySensorStates(int index, Slot s, SdlGamepad pad)
    {
        bool wantAccel = s.AccelHz > 0 && pad.CapAccel;
        bool wantGyro = s.GyroHz > 0 && pad.CapGyro;
        if (!s.SensorsNeedReconcile && s.AccelSensorOn == wantAccel && s.GyroSensorOn == wantGyro)
        {
            return true;
        }

        bool ok = false;
        string error = string.Empty;
        try
        {
            ok = GamepadAdvancedSdl.SetSensors(pad, wantAccel, wantGyro);
            if (!ok)
            {
                error = Sdl3.GetError();
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (ok)
        {
            if (s.AccelSensorOn != wantAccel) s.AccelSchedule.Reset();
            if (s.GyroSensorOn != wantGyro) s.GyroSchedule.Reset();
            s.AccelSensorOn = wantAccel;
            s.GyroSensorOn = wantGyro;
            s.SensorsNeedReconcile = false;
            s.SensorControlFailLogged = false;
            _pendingSensorStop[index] = false;
            return true;
        }

        LogOnce(ref s.SensorControlFailLogged, $"[Gamepad] slot {index} 体感传感器设置失败（accel={wantAccel} gyro={wantGyro}，{error}），停止上报");
        bool wasEnabling = wantAccel || wantGyro;
        TryDisableAllSensors(index, s, pad, "传感器设置失败后的安全关闭");
        if (wasEnabling)
        {
            // 不再重试发送失败通道；必须等主机重新请求后再启用。
            s.AccelHz = 0;
            s.GyroHz = 0;
            s.AccelSchedule.Reset();
            s.GyroSchedule.Reset();
            s.SensorsNeedReconcile = _pendingSensorStop[index];
        }
        return false;
    }

    /// <summary>强制关闭两项 SDL 传感器；成功清缓存/重试，失败保留安全重试标记（下一次 Tick 继续尽力关闭）。</summary>
    private bool TryDisableAllSensors(int index, Slot s, SdlGamepad pad, string reason)
    {
        bool ok = false;
        string error = string.Empty;
        try
        {
            ok = GamepadAdvancedSdl.SetSensors(pad, false, false);
            if (!ok) error = Sdl3.GetError();
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (ok)
        {
            s.AccelSensorOn = false;
            s.GyroSensorOn = false;
            s.SensorsNeedReconcile = false;
            s.SensorControlFailLogged = false;
            _pendingSensorStop[index] = false;
            s.AccelSchedule.Reset();
            s.GyroSchedule.Reset();
            return true;
        }

        s.SensorsNeedReconcile = true;
        _pendingSensorStop[index] = true;
        LogOnce(ref s.SensorControlFailLogged, $"[Gamepad] slot {index} 体感传感器关闭失败（{reason}，将重试）{(error.Length > 0 ? "：" + error : string.Empty)}");
        return false;
    }

    private void HandleMotionSendResult(int index, Slot s, SdlGamepad pad, byte motionType, int rc)
    {
        bool accel = motionType == GamepadAdvanced.MotionTypeAccel;
        if (rc == 0)
        {
            if (accel) s.AccelFailLogged = false;
            else s.GyroFailLogged = false;
            return;
        }

        if (rc == -2 || rc == -3 || rc == TouchUnsupportedRc)
        {
            // 不可用/主机不支持/旧 DLL：本会话停止该传感器，不再每周期重试；普通手柄输入与震动不受影响。
            if (accel)
            {
                s.AccelHz = 0;
                s.AccelSchedule.Reset();
                LogOnce(ref s.AccelFailLogged, $"[Gamepad] slot {index} 加速度计上报不可用 rc={rc}，停止该传感器");
            }
            else
            {
                s.GyroHz = 0;
                s.GyroSchedule.Reset();
                LogOnce(ref s.GyroFailLogged, $"[Gamepad] slot {index} 陀螺仪上报不可用 rc={rc}，停止该传感器");
            }

            // 立即把硬件开关同步到新速率（0=关闭）；若失败按 ApplySensorStates 的 fail-stop 降级。
            ApplySensorStates(index, s, pad);
            return;
        }

        if (accel) LogOnce(ref s.AccelFailLogged, $"[Gamepad] slot {index} 加速度计上报失败 rc={rc}，下个周期重试");
        else LogOnce(ref s.GyroFailLogged, $"[Gamepad] slot {index} 陀螺仪上报失败 rc={rc}，下个周期重试");
    }

    /// <summary>体感异常 fail-stop：立即停用所有传感器、清除主机请求与节拍；关闭失败保留重试。</summary>
    private void FailStopMotion(int index, Slot s, SdlGamepad pad, string detail)
    {
        bool disabled = TryDisableAllSensors(index, s, pad, "体感异常");
        s.AccelHz = 0;
        s.GyroHz = 0;
        s.AccelSensorOn = false;
        s.GyroSensorOn = false;
        s.AccelSchedule.Reset();
        s.GyroSchedule.Reset();
        s.SensorsNeedReconcile = _pendingSensorStop[index];
        if (disabled)
        {
            LogOnce(ref s.SensorControlFailLogged, $"[Gamepad] slot {index} 体感处理异常，已停止传感器并清除请求: {detail}");
        }
    }

    // ---- 电池：通用真实能力，动态发现后重报 caps；状态变化才发送 ----

    private void UpdateBattery(int index, Slot s, SdlGamepad pad)
    {
        bool valid;
        int sdlState, sdlPercent;
        try
        {
            // CapBattery 可能初始为 false，首次 SDL 读数成功才为真：持续轮询，MapArrival 随后重报能力位。
            valid = GamepadAdvancedSdl.TryGetBattery(pad, out sdlState, out sdlPercent);
        }
        catch (Exception ex)
        {
            LogOnce(ref s.BatteryFailLogged, $"[Gamepad] slot {index} 电池状态读取异常（忽略）: {ex.Message}");
            return;
        }

        if (!valid) return;
        if ((s.AnnouncedCaps & GamepadAdvanced.CapFlagBatteryState) == 0) return; // 主机尚未收到电量能力位：等 Arrival 更新后本 Tick/下拍再发
        if (s.BatteryUnsupported) return;

        var (state, percent) = GamepadAdvanced.MapSdlBattery(sdlState, sdlPercent);
        if (state == GamepadAdvanced.BatteryStateUnknown && percent == GamepadAdvanced.BatteryPercentageUnknown) return;
        if (s.BatterySentValid && s.BatterySentState == state && s.BatterySentPercent == percent) return;

        int rc;
        try { rc = GamepadBridge.SendControllerBattery(index, state, percent); }
        catch (Exception ex)
        {
            LogOnce(ref s.BatteryFailLogged, $"[Gamepad] slot {index} 电量上报异常（下拍重试）: {ex.Message}");
            return;
        }

        if (rc == 0)
        {
            s.BatterySentValid = true;
            s.BatterySentState = state;
            s.BatterySentPercent = percent;
            s.BatteryFailLogged = false;
            Log($"[Gamepad] slot {index} 电量上报: state={state} percent={(percent == GamepadAdvanced.BatteryPercentageUnknown ? -1 : percent)}");
        }
        else if (rc == -2 || rc == -3 || rc == TouchUnsupportedRc)
        {
            s.BatteryUnsupported = true;
            Log($"[Gamepad] slot {index} 电量上报不可用 rc={rc}，本会话停发（不影响其它功能）");
        }
        else
        {
            LogOnce(ref s.BatteryFailLogged, $"[Gamepad] slot {index} 电量上报失败 rc={rc}，下拍重试");
        }
    }

    /// <summary>
    /// 会话结束/失焦保护路径以外的释放兜底（挂起、重连清会话、拔出、错误）：释放阻力、停传感器并清空本槽高级反馈期望。
    /// 失败时标记 _pending*，由 Tick 顶部 RetrySafetyReleases 持续重试；不抛出。
    /// </summary>
    private void StopAdvancedForSlot(int index, Slot s, SdlGamepad pad, string reason)
    {
        try
        {
            if (CanUseDs5Effects(pad) && pad.CapAdaptiveTriggers)
            {
                bool hadActive = s.TriggerHardwareActive || _pendingTriggerRelease[index]
                    || (s.TriggerDirty && GamepadAdvanced.TriggerStateNonZero(s.TriggerTypeLeft, s.TriggerTypeRight, s.TriggerLeft, s.TriggerRight));
                if (hadActive)
                {
                    if (ClearHardwareTriggers(index, s, pad, reason) && s.TriggerHardwareActive == false && hadActive)
                    {
                        Log($"[Gamepad] slot {index} 自适应扳机已释放（{reason}）");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _pendingTriggerRelease[index] = true;
            Log($"[Gamepad] slot {index} 释放自适应扳机异常（将重试）: {ex.Message}");
        }
        s.TriggerDirty = false;
        s.TriggerHardwareActive = false; // 失败已记 _pendingTriggerRelease，由 RetrySafetyReleases 继续发 OFF，不依赖本标志
        s.TriggerTypeLeft = s.TriggerTypeRight = 0;
        Array.Clear(s.TriggerLeft);
        Array.Clear(s.TriggerRight);

        try
        {
            if (s.AccelSensorOn || s.GyroSensorOn || s.SensorsNeedReconcile || _pendingSensorStop[index])
            {
                TryDisableAllSensors(index, s, pad, reason);
            }
        }
        catch (Exception ex)
        {
            _pendingSensorStop[index] = true;
            Log($"[Gamepad] slot {index} 停用体感传感器异常（将重试）: {ex.Message}");
        }
        s.AccelHz = 0;
        s.GyroHz = 0;
        s.AccelSensorOn = false;
        s.GyroSensorOn = false;
        s.SensorsNeedReconcile = false;
        s.AccelSchedule.Reset();
        s.GyroSchedule.Reset();
    }

    /// <summary>Tick 顶部（即使串流未就绪）重试之前失败的阻力释放/传感器关闭，成功后撤销标记。</summary>
    private void RetrySafetyReleases()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            Slot s = _slots[i];
            SdlGamepad? pad = s.Pad;
            if (pad is null) continue;
            if (_pendingTriggerRelease[i])
            {
                if (ClearHardwareTriggers(i, s, pad, "安全释放重试"))
                {
                    // 成功清掉旧阻力后，如主机仍有非零期望（失焦期间缓存），标记重聚焦时重放；清理路径的期望已清零。
                    s.TriggerDirty = GamepadAdvanced.TriggerStateNonZero(s.TriggerTypeLeft, s.TriggerTypeRight, s.TriggerLeft, s.TriggerRight);
                }
            }
            if (_pendingSensorStop[i])
            {
                TryDisableAllSensors(i, s, pad, "安全停止传感器重试");
            }
        }
    }

    /// <summary>GamepadInput 捕获到 Tick 不可预期异常时调用：不再等待下一拍正常流程，立即尽力安全清理全部槽的高级物理状态。</summary>
    public void FailSafeReleaseAdvanced(string reason)
    {
        if (_disposed) return;
        for (int i = 0; i < _slots.Length; i++)
        {
            SdlGamepad? pad = _slots[i].Pad;
            if (pad is null) continue;
            try { StopAdvancedForSlot(i, _slots[i], pad, reason); }
            catch { /* 兜底不再抛出 */ }
        }
    }

    // ------------------------------------------------------------------ 日志与辅助

    private void Log(string message)
    {
        try { _log(message); }
        catch { /* 日志委托异常绝不影响串流 */ }
    }

    private void LogOnce(ref bool flag, string message)
    {
        if (flag) return;
        flag = true;
        Log(message);
    }

    private readonly struct TouchState
    {
        public readonly bool Down;
        public readonly float X, Y, Pressure;
        public TouchState(bool down, float x, float y, float pressure)
        {
            Down = down; X = x; Y = y; Pressure = pressure;
        }
    }

    private sealed class Slot
    {
        public SdlGamepad? Pad;
        public bool Announced;       // 主机已知该槽（位在 hostMask 中）
        public bool Removing;        // 设备已失联，等待向主机发送清位移除
        public int AnnouncedType, AnnouncedButtons, AnnouncedCaps; // 最近一次成功 Arrival 的完整通告（仅 PCM 就绪变化时重报）
        public bool ArrivalUpdateFailLogged;
        public bool HasSent;
        public int SentMask;
        public readonly int[] Sent = new int[7];
        public readonly int[] Target = new int[4];  // low, high, left, right（0..65535）

        // ---- 高级反馈（仅真实 DS5/Edge + DS5 身份模式；每槽独立，清会话时整体复位）----
        public bool PcmSlotRegistered;
        public string? PcmDevicePath;
        public byte TriggerTypeLeft, TriggerTypeRight;
        public readonly byte[] TriggerLeft = new byte[GamepadAdvanced.DsEffectPayloadSize];
        public readonly byte[] TriggerRight = new byte[GamepadAdvanced.DsEffectPayloadSize];
        public bool TriggerDirty;            // 主机期望效果尚未成功下发到硬件
        public bool TriggerHardwareActive;   // 硬件可能仍保持非中立阻力，清理时必须发全零释放
        public bool TriggerFailLogged, TriggerTxLogged;
        public bool LedFailLogged;
        public ushort AccelHz, GyroHz;       // 主机最近请求的速率；0=停用该传感器
        public bool AccelSensorOn, GyroSensorOn;
        public MotionReportScheduler AccelSchedule, GyroSchedule;
        public bool AccelFailLogged, GyroFailLogged;
        public bool AccelEnableFailLogged, GyroEnableFailLogged;
        public bool SensorControlFailLogged;
        public bool SensorsNeedReconcile;    // 传感器开关曾失败：下次即使缓存标志与目标一致也重新下发真实状态
        public bool BatterySentValid;
        public int BatterySentState, BatterySentPercent;
        public bool BatteryUnsupported;
        public bool BatteryFailLogged;
        public readonly int[] Applied = new int[4];
        public bool AppliedValid;
        public bool RumbleDirty;
        public bool RumbleForce;
        public long LastRumbleMs;
        public readonly TouchState[] TouchConfirmed = new TouchState[2]; // 每指最后一次发送成功的状态
        public bool TouchUnsupported;
        public bool ArrivalFailLogged, SendFailLogged, TouchFailLogged, RemoveFailLogged, RumbleFailLogged;
        // 震动诊断（每会话）：首次事件标记只打一次日志；计数用于会话结束统计，避免每帧日志。
        public bool RumbleRxLogged, RumbleTxLogged, RumbleNoCapLogged, RumbleTriggerNoCapLogged, RumbleUnfocusLogged;
        public long RumbleRxCount, RumbleTxCount, RumbleFailCount, RumbleNoCapCount, RumbleUnfocusStops;

        /// <summary>清本会话注册/缓存/震动诊断状态（保留 Pad 句柄）。</summary>
        public void ClearSession()
        {
            Announced = false;
            Removing = false;
            AnnouncedType = AnnouncedButtons = AnnouncedCaps = 0;
            ArrivalUpdateFailLogged = false;
            Array.Clear(TriggerLeft);
            Array.Clear(TriggerRight);
            TriggerTypeLeft = TriggerTypeRight = 0;
            TriggerDirty = false;
            TriggerHardwareActive = false;
            TriggerFailLogged = TriggerTxLogged = false;
            LedFailLogged = false;
            AccelHz = GyroHz = 0;
            AccelSensorOn = GyroSensorOn = false;
            AccelSchedule.Reset();
            GyroSchedule.Reset();
            AccelFailLogged = GyroFailLogged = false;
            AccelEnableFailLogged = GyroEnableFailLogged = false;
            SensorControlFailLogged = false;
            SensorsNeedReconcile = false;
            BatterySentValid = false;
            BatterySentState = 0;
            BatterySentPercent = 0;
            BatteryUnsupported = false;
            BatteryFailLogged = false;
            HasSent = false;
            SentMask = 0;
            Array.Clear(Sent);
            Array.Clear(Target);
            Array.Clear(Applied);
            AppliedValid = true; // 物理震动已由调用方停掉，视作全零
            RumbleDirty = false;
            RumbleForce = false;
            LastRumbleMs = 0;
            TouchConfirmed[0] = default;
            TouchConfirmed[1] = default;
            TouchUnsupported = false;
            ArrivalFailLogged = SendFailLogged = TouchFailLogged = RemoveFailLogged = RumbleFailLogged = false;
            RumbleRxLogged = RumbleTxLogged = RumbleNoCapLogged = RumbleTriggerNoCapLogged = RumbleUnfocusLogged = false;
            RumbleRxCount = RumbleTxCount = RumbleFailCount = RumbleNoCapCount = RumbleUnfocusStops = 0;
        }

        /// <summary>彻底清空并释放槽（Pad 由调用方关闭）。</summary>
        public void ResetAll()
        {
            Pad = null;
            ClearSession();
            PcmSlotRegistered = false;
            PcmDevicePath = null;
        }
    }
}
