// 原生子窗口的鼠标选项。仅由 UI 线程调用，只影响要发往远端的鼠标键和滚轮；
// Raw Input、mlsession、原生菜单和本地物理键状态不走这里的映射。
static bool g_leftDown = false;
static bool g_rightDown = false;
static bool g_midDown = false;
static bool g_swapMouseButtons = false;
static bool g_reverseMouseScroll = false;

// 远端当前实际按住的键位：1=左 2=中 4=右。与本地物理键标记分开，
// 切换映射时先释放旧键，放开的物理键之后到达的 up 不会再次发送。
static unsigned g_remoteMouseButtons = 0;
static int g_verticalWheelRemainder = 0;
static int g_horizontalWheelRemainder = 0;

static int MapNativeMouseButton(int physicalButton)
{
    if (g_swapMouseButtons)
    {
        if (physicalButton == 1) return 3;
        if (physicalButton == 3) return 1;
    }
    return physicalButton;   // 中键不交换
}

static void PressNativeMouseButton(int physicalButton)
{
    if (physicalButton == 1) g_leftDown = true;
    else if (physicalButton == 3) g_rightDown = true;
    else if (physicalButton == 2) g_midDown = true;

    const int remote = MapNativeMouseButton(physicalButton);
    const unsigned bit = 1u << (remote - 1);
    if (g_remoteMouseButtons & bit) return;
    g_remoteMouseButtons |= bit;
    MS_SendMouseButton(remote, 1);
}

// 返回本次实际抬起的远端键号；未向远端按下（或已经释放）时返回 0，不补发第二个 up。
static int ReleaseNativeMouseButton(int physicalButton)
{
    if (physicalButton == 1) g_leftDown = false;
    else if (physicalButton == 3) g_rightDown = false;
    else if (physicalButton == 2) g_midDown = false;

    const int remote = MapNativeMouseButton(physicalButton);
    const unsigned bit = 1u << (remote - 1);
    if (!(g_remoteMouseButtons & bit)) return 0;
    g_remoteMouseButtons &= ~bit;
    MS_SendMouseButton(remote, 0);
    return remote;
}

// 只释放按实际按下的远端左/右键号，不依赖当前映射；按住期间切换 swap 只走这里。
// 中键不属于交换选项，其远端按下状态和两侧物理键标记都保留给后续 up/timer 处理。
static void ReleaseRemoteSideButtons()
{
    const unsigned held = g_remoteMouseButtons & (1u | 4u);
    g_remoteMouseButtons &= ~(1u | 4u);
    if (held & 1u) MS_SendMouseButton(1, 0);
    if (held & 4u) MS_SendMouseButton(3, 0);
}

// 失焦/离开/释放捕获等全量释放走这里，仍按实际按下的远端键号抬起包括中键在内的所有键。
static void ReleaseRemoteMouseButtons()
{
    ReleaseRemoteSideButtons();
    if (g_remoteMouseButtons & 2u)
    {
        g_remoteMouseButtons &= ~2u;
        MS_SendMouseButton(2, 0);
    }
}

static void ReleaseAllButtons()
{
    g_leftDown = false;
    g_rightDown = false;
    g_midDown = false;
    ReleaseRemoteMouseButtons();
}

// timer 兜底：物理键已松开但 up 丢失时也按当前映射抬手；返回是否刚释放了远端左键。
static bool PollNativeMouseButtons(bool leftDown, bool rightDown, bool middleDown)
{
    bool releasedLeft = false;
    if (g_leftDown && !leftDown) releasedLeft |= ReleaseNativeMouseButton(1) == 1;
    if (g_rightDown && !rightDown) releasedLeft |= ReleaseNativeMouseButton(3) == 1;
    if (g_midDown && !middleDown) ReleaseNativeMouseButton(2);
    return releasedLeft;
}

static void ResetNativeMouseWheelRemainders()
{
    g_verticalWheelRemainder = 0;
    g_horizontalWheelRemainder = 0;
}

static void SetNativeMouseOptions(int swapButtons, int reverseScroll)
{
    const bool swap = swapButtons != 0;
    const bool reverse = reverseScroll != 0;
    if (swap != g_swapMouseButtons)
    {
        // 旧映射下已发出的左右键 down 先配对抬起；中键与全部物理键标记保留，随后到达的 up 不会二次发送。
        ReleaseRemoteSideButtons();
        g_swapMouseButtons = swap;
    }
    if (reverse != g_reverseMouseScroll)
    {
        g_reverseMouseScroll = reverse;
        ResetNativeMouseWheelRemainders();
    }
}

// 原始横轮沿用原来的取负，开启反转时再把两轴整体反向。每轴独立保存余数，
// 输入改方向先清掉旧方向的余数，避免正反微小增量互相抵消。
static void SendNativeMouseWheel(int delta, bool horizontal)
{
    if (delta == 0) return;
    int& remainder = horizontal ? g_horizontalWheelRemainder : g_verticalWheelRemainder;
    if (remainder != 0 && ((remainder > 0) != (delta > 0))) remainder = 0;
    remainder += delta;
    const int clicks = remainder / WHEEL_DELTA;
    remainder %= WHEEL_DELTA;
    if (clicks == 0) return;

    const int direction = g_reverseMouseScroll ? -1 : 1;
    if (horizontal) MS_SendMouseHScroll(-clicks * direction);
    else MS_SendMouseScroll(clicks * direction);
}
