// 仅由视频 HWND 所在的 UI 线程调用。Raw Input 不依赖系统光标是否还有移动空间。
static bool g_pointerLocked = false;
// 仅自动捕获过的游戏在显示菜单时启用，普通桌面、拖拽和手动释放不走此路径。
static bool g_gameMenu = false;
static bool g_blockedMenuPosition = false;
static ULONGLONG g_menuActionUntil = 0;

// 「继续」点击和 Esc/确认键先于主机光标通知。只在已捕获过的游戏菜单内留一个
// 短回程窗口；按键和真实拖拽不延迟，不向游戏发送任何补偿或归中坐标。
static void MenuAction()
{
    if (g_gameMenu) g_menuActionUntil = GetTickCount64() + 80;
}
static double g_mouseSensitivity = 1.0;
static double g_mouseFracX = 0, g_mouseFracY = 0;
static POINT g_pointerSaved = {};
static RECT g_pointerClip = {};
static RAWINPUTDEVICE g_previousMouse = {};
static void ReleaseAllButtons();

// 低级钩子会吞掉事件，系统异步按键表未必反映已按下的修饰键。
static bool HandlePointerChord(int vk, bool down)
{
    if (vk != 'Q' && vk != 'L' && vk != 'A') return false;
    if (g_localChord[vk])
    {
        if (!down) g_localChord[vk] = false;
        return true;
    }
    if (!down || g_remoteKeyDown[vk] || !g_host.child ||
        !(g_remoteKeyDown[VK_CONTROL] || g_remoteKeyDown[VK_LCONTROL] || g_remoteKeyDown[VK_RCONTROL]) ||
        !(g_remoteKeyDown[VK_MENU] || g_remoteKeyDown[VK_LMENU] || g_remoteKeyDown[VK_RMENU]) ||
        !(g_remoteKeyDown[VK_SHIFT] || g_remoteKeyDown[VK_LSHIFT] || g_remoteKeyDown[VK_RSHIFT])) return false;
    g_localChord[vk] = true;
    g_pointerCommand = vk == 'Q' ? 1 : vk == 'L' ? 2 : 3;
    if (vk == 'Q') PostMessageW(g_host.child, kReleasePointer, 0, 0);
    return true;
}

static bool PointerForeground()
{
    const HWND root = g_host.child ? GetAncestor(g_host.child, GA_ROOT) : nullptr;
    return root && root == GetForegroundWindow() && !IsIconic(root) && IsWindowVisible(g_host.child);
}

static bool VideoCenter(POINT& center)
{
    RECT rc = {};
    if (!PointerForeground() || !GetClientRect(g_host.child, &rc) || rc.right < 2 || rc.bottom < 2) return false;
    center = { rc.right / 2, rc.bottom / 2 };
    return ClientToScreen(g_host.child, &center) && MonitorFromPoint(center, MONITOR_DEFAULTTONULL);
}

// 同一进程的鼠标注册只有一份。退出时仅恢复自己接管的那一份。
static bool MouseRegistration(RAWINPUTDEVICE& mouse)
{
    UINT count = 0;
    if (GetRegisteredRawInputDevices(nullptr, &count, sizeof(mouse)) == UINT(-1)) return false;
    mouse = { 1, 2, RIDEV_REMOVE, nullptr };
    if (!count) return true;
    std::vector<RAWINPUTDEVICE> devices(count);
    const UINT n = GetRegisteredRawInputDevices(devices.data(), &count, sizeof(mouse));
    if (n == UINT(-1)) return false;
    for (UINT i = 0; i < n; ++i)
        if (devices[i].usUsagePage == 1 && devices[i].usUsage == 2) mouse = devices[i];
    return true;
}

static void ReleasePointer(bool restore)
{
    g_gameMenu = false;
    g_blockedMenuPosition = false;
    g_menuActionUntil = 0;
    if (!g_pointerLocked) return;
    g_pointerLocked = false;
    RECT current = {};
    if (!IsRectEmpty(&g_pointerClip) && GetClipCursor(&current) && EqualRect(&current, &g_pointerClip))
        ClipCursor(nullptr);
    SetRectEmpty(&g_pointerClip);
    RAWINPUTDEVICE mouse = {};
    if (MouseRegistration(mouse) && mouse.hwndTarget == g_host.child)
    {
        if (g_previousMouse.hwndTarget && !IsWindow(g_previousMouse.hwndTarget))
            g_previousMouse = { 1, 2, RIDEV_REMOVE, nullptr };
        if (!RegisterRawInputDevices(&g_previousMouse, 1, sizeof(mouse)))
            Log("pointer: restore registration failed err=%lu", GetLastError());
    }
    ReleaseAllButtons();
    g_host.lastCursor = nullptr;
    if (PointerForeground())
    {
        if (restore) SetCursorPos(g_pointerSaved.x, g_pointerSaved.y);
        SetCursor(LoadCursor(nullptr, IDC_ARROW));
    }
}

static void EnterGameMenu()
{
    // 游戏光标已在中心。不要把上次点击「继续」时保存的坐标重新注入主机。
    ReleasePointer(false);
    g_gameMenu = true;
}

static bool BlockMenuPosition(bool dragging)
{
    if (g_pointerLocked) return true;
    if (!g_gameMenu || g_pointerCommand == 1) return false;
    int visible = 1;
    MS_CursorInfo(&visible, nullptr, nullptr, nullptr, nullptr, nullptr);
    if (visible) return !dragging && GetTickCount64() < g_menuActionUntil;
    if (dragging && GetTickCount64() >= g_menuActionUntil) return false;
    // 光标隐藏通知由网络线程写入，比下一个 UI tick 早。此时绝不能把菜单坐标
    // 当作游戏内的绝对输入；也不能把离中心的距离换算成相对位移。
    if (!g_blockedMenuPosition)
    {
        Log("pointer: suppressed stale menu position after cursor hide");
        g_blockedMenuPosition = true;
    }
    return true;
}

static bool UpdatePointerClip()
{
    POINT center = {};
    if (VideoCenter(center))
    {
        // 单像素约束只定位系统指针，不对原始位移施加截断，也不需要循环 SetCursorPos。
        RECT pin = { center.x, center.y, center.x + 1, center.y + 1 };
        if (ClipCursor(&pin))
        {
            g_pointerClip = pin;
            SetCursor(nullptr);
            return true;
        }
    }
    ReleasePointer(false);
    return false;
}

static int AcquirePointer()
{
    if (g_pointerLocked) return 1;
    POINT center = {};
    if (!VideoCenter(center) || !GetCursorPos(&g_pointerSaved) ||
        WindowFromPoint(g_pointerSaved) != g_host.child || WindowFromPoint(center) != g_host.child ||
        GetCapture() || g_pointerCommand == 1) return 0;
    RAWINPUTDEVICE mouse = { 1, 2, 0, g_host.child };
    if (!MouseRegistration(g_previousMouse) || !RegisterRawInputDevices(&mouse, 1, sizeof(mouse)))
    {
        Log("pointer: Raw Input unavailable err=%lu", GetLastError());
        return 0;
    }
    g_mouseFracX = g_mouseFracY = 0;
    g_pointerLocked = true;
    if (!UpdatePointerClip()) return 0;
    g_gameMenu = false;
    g_blockedMenuPosition = false;
    g_menuActionUntil = 0;
    Log("pointer: raw input center=(%ld,%ld) saved=(%ld,%ld)", center.x, center.y, g_pointerSaved.x, g_pointerSaved.y);
    return 1;
}

static int ScaleMouseDelta(LONG delta, double& remainder)
{
    const double value = delta * g_mouseSensitivity + remainder;
    // 不在零位移时反复舍入 ±0.5，避免移动 Y 时 X 在两个像素间振荡。
    if (!delta) return 0;
    const auto rounded = llround(value);
    remainder = value - rounded;
    return rounded > 32767 ? 32767 : rounded < -32767 ? -32767 : (int)rounded;
}

static void HandleRawMouse(HRAWINPUT handle)
{
    if (!PointerForeground()) { ReleasePointer(false); return; }
    RAWINPUT input = {};
    UINT size = sizeof(input);
    if (GetRawInputData(handle, RID_INPUT, &input, &size, sizeof(RAWINPUTHEADER)) == UINT(-1) ||
        input.header.dwType != RIM_TYPEMOUSE) return;
    const auto& mouse = input.data.mouse;
    if (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) return; // 绝对定位设备不能直接当成位移
    if (!mouse.lLastX && !mouse.lLastY) return;
    int x = ScaleMouseDelta(mouse.lLastX, g_mouseFracX);
    int y = ScaleMouseDelta(mouse.lLastY, g_mouseFracY);
    if (x || y) MS_SendMouseMove(x, y);
}
