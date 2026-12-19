namespace MoonlightWinUI;

/// <summary>Arrival 调用记录（主机收到手柄到达/重报事件）。</summary>
internal readonly record struct ArrivalRecord(int Slot, int Mask, int Type, int Buttons, int Caps);

/// <summary>Send 调用记录（主机收到手柄状态）。</summary>
internal readonly record struct SendRecord(int Slot, int Mask, int Buttons, int Lt, int Rt, int Lx, int Ly, int Rx, int Ry);

/// <summary>Touch 调用记录（主机收到触摸事件）。kind 0..4 见 Limelight LiTouchEventType；Rc 为桩返回值（0 成功）。</summary>
internal readonly record struct TouchRecord(int Slot, int Kind, int Finger, float X, float Y, float Pressure, int Rc);

/// <summary>TakeFeedback 模拟的主机反馈（四路强度，0..65535）。</summary>
internal readonly record struct FeedbackSample(int Low, int High, int Left, int Right);

/// <summary>
/// 测试用的 GamepadBridge 静态桩，完全替代 native P/Invoke 桥接：
/// - 只记录生产 GamepadInput/SdlGamepad/GamepadRouter 真正发出的调用；
/// - IsConnected / 各级返回值 / 各槽反馈队列可由测试设定；
/// - 不加载 mlsession，不联网，不接触主机。
/// 与真实桥接保持相同签名（0 成功；TakeFeedback 无新数据返回 false）。
/// </summary>
internal static class GamepadBridge
{
    private static readonly object Gate = new();
    private static readonly List<ArrivalRecord> s_arrivals = new();
    private static readonly List<SendRecord> s_sends = new();
    private static readonly List<TouchRecord> s_touches = new();
    // 与真实桥语义一致：每槽保存“最新值”+“自上次读取后是否有更新”。
    // TakeFeedback 无论返回 true/false 都写出最新值；只有状态变化（含清空）才返回 true。
    private static readonly FeedbackSample[] s_latest = new FeedbackSample[4];
    private static readonly bool[] s_feedbackDirty = new bool[4];
    private static bool s_connected = true;
    private static int s_arrivalResult;
    private static int s_sendResult;
    private static int s_touchResult;

    /// <summary>模拟串流是否已连接（native 桥接的 IsConnected）。</summary>
    public static bool IsConnected
    {
        get { lock (Gate) return s_connected; }
        set { lock (Gate) s_connected = value; }
    }

    // 返回码注入：属性与方法必须操作同一组字段（s_arrivalResult 等），否则测试注入失败时无效。
    /// <summary>下一个 Arrival 的返回值（默认 0 成功）。</summary>
    public static int ArrivalResult { get => s_arrivalResult; set => s_arrivalResult = value; }
    public static int SendResult { get => s_sendResult; set => s_sendResult = value; }
    public static int TouchResult { get => s_touchResult; set => s_touchResult = value; }

    /// <summary>清空全部调用记录、反馈队列和返回值，恢复默认配置。</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            s_arrivals.Clear();
            s_sends.Clear();
            s_touches.Clear();
            Array.Clear(s_latest);
            Array.Clear(s_feedbackDirty);
            s_connected = true;
            LastLaunchMask = -1;
            s_arrivalResult = s_sendResult = s_touchResult = 0;
        }
    }

    public static int Arrival(int slot, int mask, int type, int buttons, int caps)
    {
        lock (Gate)
        {
            s_arrivals.Add(new ArrivalRecord(slot, mask, type, buttons, caps));
            return s_arrivalResult;
        }
    }

    public static int Send(int slot, int mask, int buttons, int lt, int rt, int lx, int ly, int rx, int ry)
    {
        lock (Gate)
        {
            s_sends.Add(new SendRecord(slot, mask, buttons, lt, rt, lx, ly, rx, ry));
            return s_sendResult;
        }
    }

    public static int Touch(int slot, int kind, int finger, float x, float y, float pressure)
    {
        lock (Gate)
        {
            s_touches.Add(new TouchRecord(slot, kind, finger, x, y, pressure, s_touchResult));
            return s_touchResult;
        }
    }

    /// <summary>
    /// 模拟主机反馈读取：有更新时返回 true，四值始终是该槽最新值（贴近真实 GamepadBridge 语义）。
    /// </summary>
    public static bool TakeFeedback(int slot, out int low, out int high, out int left, out int right)
    {
        lock (Gate)
        {
            if (slot >= 0 && slot < s_latest.Length)
            {
                var fb = s_latest[slot];
                low = fb.Low;
                high = fb.High;
                left = fb.Left;
                right = fb.Right;
                bool dirty = s_feedbackDirty[slot];
                s_feedbackDirty[slot] = false;
                return dirty;
            }
        }
        low = high = left = right = 0;
        return false;
    }

    /// <summary>生产代码可能调用（真实桥有该接口）；记录启动位图快照供断言。</summary>
    public static void SetLaunchMask(int mask)
    {
        lock (Gate) LastLaunchMask = mask & 0x0F;
    }

    public static int LastLaunchMask { get; private set; } = -1;

    // ---------------- 测试侧辅助 ----------------

    /// <summary>模拟主机下发一组新反馈（覆盖该槽“最新值”并标记有更新）。</summary>
    public static void EnqueueFeedback(int slot, int low, int high, int left, int right)
    {
        lock (Gate)
        {
            if (slot < 0 || slot >= s_latest.Length) throw new ArgumentOutOfRangeException(nameof(slot));
            s_latest[slot] = new FeedbackSample(low, high, left, right);
            s_feedbackDirty[slot] = true;
        }
    }

    /// <summary>模拟原生层清空该槽反馈（拔出/重连时发生）：最新值归零并标记有更新。</summary>
    public static void ClearFeedback(int slot)
    {
        lock (Gate)
        {
            s_latest[slot] = default;
            s_feedbackDirty[slot] = true;
        }
    }

    public static FeedbackSample LatestFeedback(int slot)
    {
        lock (Gate) return s_latest[slot];
    }

    public static ArrivalRecord[] Arrivals() { lock (Gate) return s_arrivals.ToArray(); }
    public static SendRecord[] Sends() { lock (Gate) return s_sends.ToArray(); }
    public static TouchRecord[] Touches() { lock (Gate) return s_touches.ToArray(); }

    public static void ClearCalls()
    {
        lock (Gate)
        {
            s_arrivals.Clear();
            s_sends.Clear();
            s_touches.Clear();
        }
    }

    /// <summary>该槽反馈是否处于“有更新未读取”状态。</summary>
    public static bool FeedbackDirty(int slot)
    {
        lock (Gate) return s_feedbackDirty[slot];
    }
}
