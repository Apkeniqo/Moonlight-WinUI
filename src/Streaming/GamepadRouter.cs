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

    private readonly Action<string> _log;
    private readonly bool _xboxEnabled;
    private readonly bool _dualSenseEnabled;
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

    public GamepadRouter(Action<string> log, bool xboxEnabled, bool dualSenseEnabled)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _xboxEnabled = xboxEnabled;
        _dualSenseEnabled = dualSenseEnabled;
        for (int i = 0; i < _slots.Length; i++) _slots[i] = new Slot();
    }

    /// <summary>刷新设备、清上轮全部本地状态，返回初始活动槽位 mask（供串流启动位图）；不调用 Arrival/Send。</summary>
    public int Prepare()
    {
        if (_disposed) return 0;
        CloseAndResetAll();
        _ignored.Clear();
        _capacityLogged.Clear();
        _refreshFailLogged = _sendExceptionLogged = _slotExceptionLogged = false;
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

        if (!IsBridgeReady())
        {
            if (_wasConnected || _hostMask != 0)
            {
                ClearHostSession();
                if (_wasConnected) Log("[Gamepad] 串流未就绪：停震、清本地注册，待就绪后重报");
            }
            _wasConnected = false;
            return;
        }
        if (!_wasConnected)
        {
            // 新连接会话（含重连/挂起后恢复）：原生已清空，本地同步清注册并强制重报。
            ClearHostSession();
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
            if (pad is null || !s.Announced) continue;
            try
            {
                UpdateInput(i, s, pad, focused);
                UpdateTouch(i, s, pad, focused);
                UpdateFeedback(i, s, pad, focused);
                _slotExceptionLogged = false;
            }
            catch (Exception ex) { LogOnce(ref _slotExceptionLogged, "[Gamepad] 读取/处理手柄异常，下个 Tick 重试: " + ex.Message); }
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
            CloseAndResetAll();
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
        finally { _disposed = true; }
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
            s.Pad = pad;
            _capacityLogged.Remove(id);
            Log($"[Gamepad] slot {slot} 已连接: {pad.Name} kind={pad.Kind} sdlType={pad.SdlType} vendor=0x{pad.Vendor:X4} product=0x{pad.Product:X4} caps=0x{pad.Caps:X} buttons=0x{pad.SupportedButtons:X} touchFingers={pad.TouchFingers}");
        }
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
        pad.StopRumble(); // 断开即停震
        pad.Dispose();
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

    /// <summary>停震并清空当前会话的注册/输入/触摸/震动状态（保留已打开的 Pad 句柄）。</summary>
    private void ClearHostSession()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Pad?.StopRumble();
            _slots[i].ClearSession();
        }
        _hostMask = 0;
    }

    /// <summary>停震、关闭所有 SDL 手柄并清空全部本地状态（Prepare/Suspend/Dispose）。</summary>
    private void CloseAndResetAll()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            Slot s = _slots[i];
            if (s.Pad is not null)
            {
                s.Pad.StopRumble();
                s.Pad.Dispose();
            }
            s.ResetAll();
        }
        _hostMask = 0;
        _wasConnected = false;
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
            if (pad is null || s.Announced) continue;
            int newMask = _hostMask | (1 << i);
            int rc = GamepadBridge.Arrival(i, newMask, pad.LimelightType, pad.SupportedButtons, pad.Caps);
            if (rc == 0)
            {
                _hostMask = newMask;
                s.Announced = true;
                s.Removing = false;
                s.HasSent = false;
                s.SentMask = 0;
                if (s.ArrivalFailLogged)
                {
                    s.ArrivalFailLogged = false;
                    Log($"[Gamepad] slot {i} Arrival 已恢复");
                }
                Log($"[Gamepad] slot {i} Arrival: mask=0x{newMask:X} type={pad.LimelightType} buttons=0x{pad.SupportedButtons:X} caps=0x{pad.Caps:X}");
            }
            else LogOnce(ref s.ArrivalFailLogged, $"[Gamepad] slot {i} Arrival 失败 rc={rc}，下个 Tick 重试");
        }
    }

    // ------------------------------------------------------------------ 输入状态

    private void UpdateInput(int index, Slot s, SdlGamepad pad, bool focused)
    {
        pad.ReadState(out int buttons, out int lt, out int rt, out int lx, out int ly, out int rx, out int ry);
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
            s.RumbleDirty = true;
            s.RumbleForce = true; // 主机更新立即重发（同值时 SDL 只延长到期时间）
        }
        if (!focused)
        {
            StopRumble(s, pad);
            return;
        }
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
        bool ok = true, sentAny = false;
        if (pad.CapRumble && (!s.AppliedValid || s.Applied[0] != low || s.Applied[1] != high || force))
        {
            ok &= pad.Rumble((ushort)low, (ushort)high);
            sentAny = true;
        }
        if (pad.CapTriggerRumble && (!s.AppliedValid || s.Applied[2] != left || s.Applied[3] != right || force))
        {
            ok &= pad.RumbleTriggers((ushort)left, (ushort)right);
            sentAny = true;
        }
        if (!ok)
        {
            LogOnce(ref s.RumbleFailLogged, $"[Gamepad] slot {index} 震动下发失败（low={low} high={high} left={left} right={right}），下个 Tick 重试");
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
        public bool HasSent;
        public int SentMask;
        public readonly int[] Sent = new int[7];
        public readonly int[] Target = new int[4];  // low, high, left, right（0..65535）
        public readonly int[] Applied = new int[4];
        public bool AppliedValid;
        public bool RumbleDirty;
        public bool RumbleForce;
        public long LastRumbleMs;
        public readonly TouchState[] TouchConfirmed = new TouchState[2]; // 每指最后一次发送成功的状态
        public bool TouchUnsupported;
        public bool ArrivalFailLogged, SendFailLogged, TouchFailLogged, RemoveFailLogged, RumbleFailLogged;

        /// <summary>清本会话注册/缓存（保留 Pad 句柄）。</summary>
        public void ClearSession()
        {
            Announced = false;
            Removing = false;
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
        }

        /// <summary>彻底清空并释放槽（Pad 由调用方关闭）。</summary>
        public void ResetAll()
        {
            Pad = null;
            ClearSession();
        }
    }
}
