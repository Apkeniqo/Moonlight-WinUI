// streamwin.cpp —— 纯 Win32 串流窗口（系统标题栏 + 视频子窗口 + 悬浮菜单按钮）
//
// 这版回到「原生标题栏」：不处理 WM_NCCALCSIZE，客户区就在标题栏下方；
// 标题栏按钮由系统按标准布局绘制（✕ 贴住窗口可见边缘，和资源管理器一致）。
// 菜单按钮做成浮窗（popup，圆角矩形），定位在系统标题栏按钮左侧。

#include <windows.h>
#include <windowsx.h>
#include <dwmapi.h>
#include <gdiplus.h>
#include <cstdarg>
#include <cstdio>
#include "logpath.h"
#include <string>

#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "gdiplus.lib")

extern "C" {
int  ML_HostChildWin32(void* parent, int w, int h);
void ML_Resize(int w, int h);
void ML_SetFixedSwapSize(int w, int h);
void ML_SetGearEnabled(int enabled);
void ML_PointerWindowChanged(int active);
void ML_ClearToBlack(void);
void PNL_RequestOpen(void);
void HudMoveNow(void);
}

// 串流窗口移动/缩放时同步回调 C#（面板实时跟随用，比轮询更跟手）
typedef void (*MoveCallback)();
MoveCallback g_moveCallback = nullptr;


namespace {

HWND g_win = nullptr;
int  g_backdropKind = 0;   // 0..2 = 有材质（客户区不画背景，让材质透出来），3 = 无材质
HWND g_menu = nullptr;
HWND g_follow = nullptr;   // WinUI 面板窗口：随串流窗口实时居中
bool g_closed = false;
bool g_fullscreen = false;
int g_aspectW = 16;
bool g_adjustingAspect = false;
int g_aspectH = 9;
constexpr wchar_t kStreamTitle[] = L"Moonlight for Windows 串流";
std::wstring g_title = kStreamTitle;

int g_menuSize = 44;
bool g_menuHover = false;
int  g_snapTargetX = 0, g_snapTargetY = 0;   // 吸附目标（动画用）
bool g_snapAnimating = false;
bool g_menuHidden = false;                   // 已半隐藏到边缘
bool g_snapToHide = false;                   // 当前吸附动画的目标是"半隐藏位"
int g_snapStartX = 0, g_snapStartY = 0;       // 动画起点
int g_snapCtrl1X = 0, g_snapCtrl1Y = 0;       // 三次贝塞尔控制点 1（起点方向）
int g_snapCtrl2X = 0, g_snapCtrl2Y = 0;       // 三次贝塞尔控制点 2（终点切向）
ULONGLONG g_snapStartTick = 0;                // 动画开始时刻
const int kSnapDurationMs = 260;              // 吸附时长

extern int g_menuEdge;   // 定义在下面（贴着哪条边）

// 由起点/终点算控制点。
// 终点切向由「控制点 -> 终点」决定：让控制点和终点在贴边方向对齐，
// 这样动画是沿边滑进去的，而不是垂直撞到边上。
void SetupSnapPath(int fromX, int fromY, int toX, int toY)
{
    g_snapStartX = fromX;
    g_snapStartY = fromY;
    g_snapStartTick = GetTickCount64();

    const double dx = (double)(toX - fromX);
    const double dy = (double)(toY - fromY);

    // g_menuEdge: 0右 1左 2上 3下
    if (g_menuEdge == 0 || g_menuEdge == 1)
    {
        // 贴左右边：先横向靠近（P1 沿起点方向 40%），再沿边竖直滑入（P2 与终点同 X）
        g_snapCtrl1X = (int)(fromX + dx * 0.4);
        g_snapCtrl1Y = fromY;
        g_snapCtrl2X = toX;
        g_snapCtrl2Y = (int)(toY - dy * 0.4);
    }
    else
    {
        // 贴上下边：先纵向靠近，再沿边水平滑入
        g_snapCtrl1X = fromX;
        g_snapCtrl1Y = (int)(fromY + dy * 0.4);
        g_snapCtrl2X = (int)(toX - dx * 0.4);
        g_snapCtrl2Y = toY;
    }
}
int  g_menuEdge = 0;                         // 0右 1左 2上 3下
ULONGLONG g_menuLastActive = 0;              // 最后一次悬停/拖动时间
const int kMenuTimerId = 4;                  // 吸附/半隐藏定时器

WINDOWPLACEMENT g_prevPlacement = { sizeof(WINDOWPLACEMENT) };
LONG_PTR g_prevStyle = 0;

// ---------------- 诊断 ----------------

// 记到 exe 目录的 decoder.log，用来判断"闪退"到底发生在点菜单之前还是之后
static bool g_loggingEnabled = true;

extern "C" __declspec(dllexport) void SUI_SetLoggingEnabled(int enabled)
{
    g_loggingEnabled = (enabled != 0);
}

void Diag(const char* fmt, ...)
{
    if (!g_loggingEnabled)
    {
        return;
    }

    char line[512] = {};
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);

    SYSTEMTIME st;
    GetLocalTime(&st);

    // 日志统一落 %LOCALAPPDATA%\MoonlightForPC（见 logpath.h）：
    // 安装版在 Program Files，以前写 exe 目录会静默失败、日志全丢
    FILE* f = ML_OpenLogFile("decoder.log");
    if (f)
    {
        fprintf(f, "%02d:%02d:%02d.%03d [menu] %s\n",
                st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, line);
        fclose(f);
    }
}

// ---------------- 背景 ----------------

void ApplyBackdrop(HWND hwnd)
{
    BOOL dark = TRUE;
    DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, &dark, sizeof(dark));

    // 关掉这个窗口的 DWM 过渡动画（最大化/最小化/还原的缩放动画）。
    // HDR 下 DWM 动画期间合成器会闪一帧白屏（同步链还没重建完），
    // 关掉动画后直接切到目标尺寸，不再有白帧。只影响本窗口，不改系统设置。
    BOOL forceDisabled = TRUE;
    DwmSetWindowAttribute(hwnd, 26 /* DWMWA_TRANSITIONS_FORCEDISABLED */, &forceDisabled, sizeof(forceDisabled));

    int backdrop = 2;   // Mica
    DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, &backdrop, sizeof(backdrop));

    // 窗口保持 Win11 圆角（画面会跟着圆角走，见 ResizeVideo 的注释）
    int corner = 2;
    DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, &corner, sizeof(corner));

    // 恢复系统的 1px 边框（之前设成 DWMWA_COLOR_NONE 去掉边框，结果窗口看着"没边"，
    // 而且圆角只画在标题栏、底部仍是方的）。这里改回默认边框色。
}

// ---------------- 悬浮菜单按钮（圆角浮窗） ----------------

void PaintMenuButton(HWND hwnd)
{
    PAINTSTRUCT ps = {};
    auto dc = BeginPaint(hwnd, &ps);

    RECT rc = {};
    GetClientRect(hwnd, &rc);

    // 圆角矩形底
    HBRUSH bg = CreateSolidBrush(RGB(48, 48, 48));
    auto pen = CreatePen(PS_SOLID, 1, RGB(80, 80, 80));
    auto oldBrush = SelectObject(dc, bg);
    auto oldPen = SelectObject(dc, pen);
    RoundRect(dc, 0, 0, rc.right, rc.bottom, 18, 18);
    SelectObject(dc, oldBrush);
    SelectObject(dc, oldPen);
    DeleteObject(bg);
    DeleteObject(pen);

    // ☰
    SetBkMode(dc, TRANSPARENT);
    SetTextColor(dc, RGB(235, 235, 235));
    auto font = CreateFontW(-(int)(g_menuSize * 0.5), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                            OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH,
                            L"Segoe MDL2 Assets");
    auto oldFont = SelectObject(dc, font);
    DrawTextW(dc, L"\uE700", -1, &rc, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
    SelectObject(dc, oldFont);
    DeleteObject(font);

    EndPaint(hwnd, &ps);
}

void ApplyRoundRegion(HWND hwnd)
{
    RECT rc = {};
    GetClientRect(hwnd, &rc);
    auto rgn = CreateRoundRectRgn(0, 0, rc.right + 1, rc.bottom + 1, 18, 18);
    SetWindowRgn(hwnd, rgn, TRUE);
}

int g_menuX = -1;
int g_menuY = -1;
bool g_menuDragging = false;
bool g_menuMoved = false;
POINT g_menuDragStart = {};

// 最大化（非全屏）时，Win11 的客户区顶部可能高于标题栏按钮的实际下沿：
// 系统把客户区向上裁短，但原生标题按钮仍按正常标题区高度绘制，底部会压进客户区。
// 只预留二者重叠的差值；非最大化、全屏、无标题栏时为 0。视频与状态遮罩共用这个差值。
static int GetCaptionInset(HWND hwnd, int* outCaptionBottom = nullptr, int* outNormalBottom = nullptr)
{
    if (outCaptionBottom) { *outCaptionBottom = 0; }
    if (outNormalBottom) { *outNormalBottom = 0; }

    if (!hwnd || g_fullscreen || !IsZoomed(hwnd))
    {
        return 0;
    }

    const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    if ((style & WS_CAPTION) != WS_CAPTION)
    {
        return 0;
    }

    RECT wr = {};
    RECT cr = {};
    POINT clientOrigin = { 0, 0 };
    if (!GetWindowRect(hwnd, &wr) || !GetClientRect(hwnd, &cr) || !ClientToScreen(hwnd, &clientOrigin))
    {
        return 0;
    }

    const int clientH = (int)(cr.bottom - cr.top);
    if (clientH < 2)
    {
        return 0;
    }

    UINT dpi = GetDpiForWindow(hwnd);
    if (dpi == 0)
    {
        dpi = 96;
    }

    // 按当前 DPI 取正常标题区高度（标题文字区 + 边框 + 边框填充）。
    // 兜底基准用工作区可见顶部，而不是带负边框的 GetWindowRect().top，
    // 否则最大化窗口外扩的不可见边框会被重复扣掉。
    const int captionMetric = GetSystemMetricsForDpi(SM_CYCAPTION, dpi)
                            + GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi)
                            + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);

    int visibleTop = (int)wr.top;
    MONITORINFO mi = { sizeof(mi) };
    if (GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &mi))
    {
        visibleTop = (int)max((int)wr.top, (int)mi.rcWork.top);
    }

    const int normalBottom = visibleTop + captionMetric;

    // 优先用 DWM 返回的实际按钮下沿（window-relative → 屏幕坐标）。
    // 某些状态下系统会把按钮下沿裁到与 clientTop 齐平，因此仍与正常标题区
    // 指标取合理上界；无效或异常大的结果不采用，避免预留过多。
    int captionBottom = normalBottom;
    RECT buttons = {};
    const HRESULT hr = DwmGetWindowAttribute(hwnd, DWMWA_CAPTION_BUTTON_BOUNDS, &buttons, sizeof(buttons));
    if (SUCCEEDED(hr) && buttons.right > buttons.left && buttons.bottom > buttons.top &&
        buttons.top >= 0 && buttons.bottom <= (wr.bottom - wr.top))
    {
        const int dwmBottom = (int)(wr.top + buttons.bottom);
        const int slack = MulDiv(4, (int)dpi, 96);
        if (dwmBottom > captionBottom && dwmBottom <= normalBottom + slack)
        {
            captionBottom = dwmBottom;
        }
    }

    int inset = captionBottom - (int)clientOrigin.y;
    if (inset < 0)
    {
        inset = 0;
    }
    if (inset > clientH - 2)
    {
        inset = clientH - 2;
    }

    if (outCaptionBottom) { *outCaptionBottom = captionBottom; }
    if (outNormalBottom) { *outNormalBottom = normalBottom; }
    return inset;
}

// 菜单按钮是 WS_CHILD（父窗口客户区坐标），所有位置都用客户区矩形
bool GetMenuScreenRect(RECT* out)
{
    if (!g_win || !out)
    {
        return false;
    }

    GetClientRect(g_win, out);
    return true;
}

void ClampMenu()
{
    RECT rc = {};
    if (!GetMenuScreenRect(&rc))
    {
        return;
    }

    const int size = g_menuSize;
    if (g_menuX < rc.left) { g_menuX = rc.left; }
    if (g_menuY < rc.top) { g_menuY = rc.top; }
    if (g_menuX > rc.right - size) { g_menuX = rc.right - size; }
    if (g_menuY > rc.bottom - size) { g_menuY = rc.bottom - size; }
}

// 实测非客户区尺寸（窗口矩形 - 客户区）：ncW 含左右边框，ncH 含标题栏 + 下边框。
// 用它而不是 AdjustWindowRect 估算，DPI 变过或被系统微调过时也不会算错。
bool GetNonClientSize(HWND hwnd, int* ncW, int* ncH)
{
    RECT wr = {};
    RECT cr = {};
    if (!hwnd || !GetWindowRect(hwnd, &wr) || !GetClientRect(hwnd, &cr))
    {
        if (ncW) { *ncW = 0; }
        if (ncH) { *ncH = 0; }
        return false;
    }

    if (ncW) { *ncW = (int)((wr.right - wr.left) - (cr.right - cr.left)); }
    if (ncH) { *ncH = (int)((wr.bottom - wr.top) - (cr.bottom - cr.top)); }
    return true;
}

void PositionMenuButton()
{
    if (!g_win || !g_menu || g_fullscreen)
    {
        return;
    }

    if (g_menuX < 0 || g_menuY < 0)
    {
        // 首次：放画面右上角（屏幕坐标，与 SetWindowPos 保持一致）
        RECT rc = {};
        if (GetMenuScreenRect(&rc))
        {
            g_menuX = rc.right - g_menuSize - 16;
            g_menuY = rc.top + 14;
        }
    }

    ClampMenu();
    SetWindowPos(g_menu, HWND_TOP, g_menuX, g_menuY, g_menuSize, g_menuSize, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    ApplyRoundRegion(g_menu);
}

// 松手后吸附到最近的边
void SnapMenuToEdge()
{
    RECT rc = {};
    if (!GetMenuScreenRect(&rc))
    {
        return;
    }

    const int size = g_menuSize;
    const int margin = 12;   // 保持吸附后离边缘的间距
    const int dl = g_menuX - rc.left;
    const int dr = (rc.right - size) - g_menuX;
    const int dt = g_menuY - rc.top;
    const int db = (rc.bottom - size) - g_menuY;

    int best = 0;
    int bestDist = dr;
    if (dl < bestDist) { bestDist = dl; best = 1; }
    if (dt < bestDist) { bestDist = dt; best = 2; }
    if (db < bestDist) { best = 3; }

    g_menuEdge = best;
    g_snapTargetX = g_menuX;   // 另一轴保持当前位置（否则会跑到别的角）
    g_snapTargetY = g_menuY;
    if (best == 0) { g_snapTargetX = rc.right - size - margin; }
    else if (best == 1) { g_snapTargetX = margin; }
    else if (best == 2) { g_snapTargetY = margin; }
    else { g_snapTargetY = rc.bottom - size - margin; }

    // 曲线吸附（ease-out cubic + 二次贝塞尔路径，200ms）
    SetupSnapPath(g_menuX, g_menuY, g_snapTargetX, g_snapTargetY);
    g_snapAnimating = true;
    g_snapToHide = false;
    g_menuHidden = false;
    g_menuLastActive = GetTickCount64();
    if (g_win) { SetTimer(g_win, kMenuTimerId, 16, nullptr); }
}

// 无操作 2 秒：半隐藏到贴着的画面边缘
void HideMenuToEdge()
{
    if (!g_menu || !g_win)
    {
        return;
    }

    RECT rc = {};
    if (!GetMenuScreenRect(&rc))
    {
        return;
    }
    const int size = g_menuSize;

    // 起点必须是当前位置：先记下来，不能先改 g_menuX/g_menuY（否则动画零位移）
    const int startX = g_menuX;
    const int startY = g_menuY;

    int targetX = startX;
    int targetY = startY;
    switch (g_menuEdge)
    {
    case 1:  targetX = rc.left - size / 2 + 2; break;     // 左
    case 2:  targetY = rc.top - size / 2 + 2; break;      // 上
    case 3:  targetY = rc.bottom - size / 2; break;       // 下
    default: targetX = rc.right - size / 2; break;        // 右
    }

    g_snapTargetX = targetX;
    g_snapTargetY = targetY;

    Diag("menu hide animate: edge=%d from=%d,%d to=%d,%d", g_menuEdge, startX, startY, targetX, targetY);
    SetupSnapPath(startX, startY, targetX, targetY);
    g_snapToHide = true;
    g_snapAnimating = true;
    SetTimer(g_win, kMenuTimerId, 16, nullptr);
}

LRESULT CALLBACK MenuProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg)
    {
    case WM_PAINT:
        PaintMenuButton(hwnd);
        return 0;

    case WM_MOUSELEAVE:
        g_menuHover = false;
        g_menuLastActive = GetTickCount64();
        SetLayeredWindowAttributes(hwnd, 0, 140, LWA_ALPHA);   // 未悬停：半透明
        return 0;

    case WM_SETCURSOR:
        SetCursor(LoadCursor(nullptr, IDC_ARROW));
        return TRUE;

    case WM_LBUTTONDOWN:
    {
        g_menuDragging = true;
        g_menuMoved = false;
        g_snapAnimating = false;   // 拖动开始：取消未完成的吸附动画
        POINT pt = { GET_X_LPARAM(lp), GET_Y_LPARAM(lp) };
        ClientToScreen(hwnd, &pt);
        g_menuDragStart = pt;
        SetCapture(hwnd);
        return 0;
    }

    case WM_MOUSEMOVE:
        g_menuLastActive = GetTickCount64();
        if (g_menuHidden)
        {
            // 鼠标移到露出的那一半：立即收回来
            g_menuHidden = false;
            SnapMenuToEdge();
        }
        if (!g_menuHover)
        {
            g_menuHover = true;
            SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
            TRACKMOUSEEVENT tme = {};
            tme.cbSize = sizeof(TRACKMOUSEEVENT);
            tme.dwFlags = TME_LEAVE;
            tme.hwndTrack = hwnd;
            TrackMouseEvent(&tme);
        }
        if (g_menuDragging && g_win)
        {
            POINT pt = {};
            GetCursorPos(&pt);
            const int dx = pt.x - g_menuDragStart.x;
            const int dy = pt.y - g_menuDragStart.y;
            if (abs(dx) + abs(dy) > 3) { g_menuMoved = true; }

            POINT origin = { dx, dy };
            RECT rc = {};
            GetClientRect(g_win, &rc);
            g_menuX = origin.x + (g_menuX >= 0 ? g_menuX : rc.right - 32 - 16);
            g_menuY = origin.y + (g_menuY >= 0 ? g_menuY : 14);
            ClampMenu();
            SetWindowPos(hwnd, HWND_TOP, g_menuX, g_menuY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
            g_menuDragStart = pt;
        }
        return 0;

    case WM_LBUTTONUP:
        if (g_menuDragging)
        {
            g_menuDragging = false;
            ReleaseCapture();
            if (g_menuMoved)
            {
                SnapMenuToEdge();
            }
            else
            {
                Diag("menu click → PNL_RequestOpen");
                PNL_RequestOpen();   // 由 C# 带当前设置打开面板
            }
            return 0;
        }
        break;

    case WM_ERASEBKGND:
        return 1;

    default:
        break;
    }

    return DefWindowProcW(hwnd, msg, wp, lp);
}

void CenterFollowWindow()
{
    if (!g_win || !g_follow || !IsWindow(g_follow) || !IsWindowVisible(g_follow))
    {
        return;
    }

    RECT client = {};
    GetClientRect(g_win, &client);

    // 弹窗尺寸由 C#（ControlWindow.ShowAt）决定，这里只负责居中。
    // 必须按弹窗的**真实**尺寸算：这段以前按 0.72*client 算出一个"期望尺寸"，
    // 但 SetWindowPos 带的是 SWP_NOSIZE（不改变尺寸），于是每次重新居中都会把
    // 左上角算偏（真实 620x420 vs 算出来的 910x512 → 左移 ~150px、上移 ~30px）。
    // 串流窗口一收到 WM_ACTIVATE（点弹窗外/关弹窗时都会）就会看到这一跳。
    RECT panel = {};
    if (!GetWindowRect(g_follow, &panel))
    {
        return;
    }

    const int pw = panel.right - panel.left;
    const int ph = panel.bottom - panel.top;
    if (pw <= 0 || ph <= 0)
    {
        return;
    }

    POINT pt = { (client.right - pw) / 2, (client.bottom - ph) / 2 };
    ClientToScreen(g_win, &pt);
    SetWindowPos(g_follow, nullptr, pt.x, pt.y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
}

// ---------------- 视频布局 ----------------

// ---- HDR 固定交换链尺寸 ----
// 全屏（铺满显示器）时视频区域会有多大：按流比例 fit 显示器。
// mlrender 在 HDR 会话用它当交换链固定尺寸，全屏/最大化/还原切换时不再 ResizeBuffers
// （resize 后新 surface 未绘制、色彩空间要重设，是 HDR 白闪的直接触发点）。
static int g_fixedVideoW = 0;
static int g_fixedVideoH = 0;

void UpdateFixedVideoSize()
{
    if (!g_win || g_aspectW <= 0 || g_aspectH <= 0)
    {
        return;
    }

    MONITORINFO mi = { sizeof(mi) };
    if (!GetMonitorInfoW(MonitorFromWindow(g_win, MONITOR_DEFAULTTOPRIMARY), &mi))
    {
        return;
    }

    const int sw = mi.rcMonitor.right - mi.rcMonitor.left;
    const int sh = mi.rcMonitor.bottom - mi.rcMonitor.top;
    if (sw < 64 || sh < 64)
    {
        return;
    }

    int w = sw;
    int h = (int)((double)sw * g_aspectH / g_aspectW);
    if (h > sh)
    {
        h = sh;
        w = (int)((double)sh * g_aspectW / g_aspectH);
    }

    w = (int)max(2, w);
    h = (int)max(2, h);

    if (w == g_fixedVideoW && h == g_fixedVideoH)
    {
        return;
    }

    g_fixedVideoW = w;
    g_fixedVideoH = h;
    ML_SetFixedSwapSize(w, h);

    Diag("固定交换链尺寸下发：%dx%d（显示器 %dx%d，流比例 %d:%d）",
         w, h, sw, sh, g_aspectW, g_aspectH);
}

void ResizeVideo()
{
    if (!g_win)
    {
        return;
    }

    RECT rc = {};
    GetClientRect(g_win, &rc);

    int captionBottom = 0;
    int normalCaptionBottom = 0;
    const int captionInset = GetCaptionInset(g_win, &captionBottom, &normalCaptionBottom);

    const int clientW = (int)(rc.right - rc.left);
    const int clientH = (int)(rc.bottom - rc.top);
    const int availW = (int)max(2, clientW);
    const int availH = (int)max(2, clientH - captionInset);

    // 保持流的宽高比：比例一致时正好铺满可用内容区（最大化时顶部已让出标题栏差值）；
    // 比例不一致时上下/左右留黑边，并在剩余区域内居中。
    int vw = availW;
    int vh = (int)((double)availW * g_aspectH / g_aspectW);
    if (vh > availH)
    {
        vh = availH;
        vw = (int)((double)availH * g_aspectW / g_aspectH);
    }

    vw = (int)max(2, vw);
    vh = (int)max(2, vh);

    const int vx = (int)rc.left + (availW - vw) / 2;
    const int vy = (int)rc.top + captionInset + (availH - vh) / 2;

    auto child = FindWindowExW(g_win, nullptr, L"MoonlightChildVideoWin32", nullptr);
    if (child)
    {
        SetWindowPos(child, nullptr, vx, vy, vw, vh, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // 布局诊断：只在最大化存在顶部预留、或刚从该状态恢复，且预留/尺寸变化时记一条，避免刷屏。
    static int s_lastCaptionInset = 0;
    static UINT s_lastCaptionDpi = 0;
    static int s_lastCaptionClientW = 0;
    static int s_lastCaptionClientH = 0;
    if (captionInset > 0 || s_lastCaptionInset > 0)
    {
        const UINT captionDpi = GetDpiForWindow(g_win);
        if (captionInset != s_lastCaptionInset || captionDpi != s_lastCaptionDpi ||
            clientW != s_lastCaptionClientW || clientH != s_lastCaptionClientH)
        {
            RECT wr = {};
            POINT origin = { 0, 0 };
            GetWindowRect(g_win, &wr);
            ClientToScreen(g_win, &origin);
            Diag("视频布局: zoom=%d fullscreen=%d dpi=%u window=%d,%d,%d,%d client=%dx%d origin=%d,%d captionBottom=%d normalBottom=%d inset=%d video=%dx%d@%d,%d",
                 IsZoomed(g_win) ? 1 : 0, g_fullscreen ? 1 : 0, captionDpi,
                 (int)wr.left, (int)wr.top, (int)(wr.right - wr.left), (int)(wr.bottom - wr.top),
                 clientW, clientH, (int)origin.x, (int)origin.y,
                 captionBottom, normalCaptionBottom, captionInset, vw, vh, vx, vy);
            s_lastCaptionInset = captionInset;
            s_lastCaptionDpi = captionDpi;
            s_lastCaptionClientW = clientW;
            s_lastCaptionClientH = clientH;
        }
    }

    UpdateFixedVideoSize();
    ML_Resize(vw, vh);
}

// ---------------- 全屏 ----------------

void ToggleFullscreen(HWND hwnd)
{
    {
        // 全屏排查日志：显示器 / 窗口 / 客户区 / 视频子窗口
        MONITORINFO dmi = { sizeof(dmi) };
        GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTOPRIMARY), &dmi);
        RECT dwr = {}, dcr = {};
        GetWindowRect(hwnd, &dwr);
        GetClientRect(hwnd, &dcr);
        char buf[512] = {};
        std::snprintf(buf, sizeof(buf),
            "ToggleFullscreen(enter=%d) monitor=%dx%d@%d,%d window=%dx%d@%d,%d client=%dx%d dpi=%u",
            g_fullscreen ? 0 : 1,
            (int)(dmi.rcMonitor.right - dmi.rcMonitor.left), (int)(dmi.rcMonitor.bottom - dmi.rcMonitor.top),
            (int)dmi.rcMonitor.left, (int)dmi.rcMonitor.top,
            (int)(dwr.right - dwr.left), (int)(dwr.bottom - dwr.top), (int)dwr.left, (int)dwr.top,
            (int)dcr.right, (int)dcr.bottom, GetDpiForWindow(hwnd));
        Diag("%s", buf);
    }

    if (!g_fullscreen)
    {
        g_prevStyle = GetWindowLongPtrW(hwnd, GWL_STYLE);
        GetWindowPlacement(hwnd, &g_prevPlacement);

        MONITORINFO mi = { sizeof(mi) };
        GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTOPRIMARY), &mi);

        // 关键：先把 g_fullscreen 置位、并临时关掉"收敛到流比例"，否则下面 SetWindowPos
        // 触发的 WM_SIZE 里 g_fullscreen 还是 false，会被兜底逻辑把窗口缩回流比例（全屏露桌面）。
        g_fullscreen = true;
        g_adjustingAspect = true;

        SetWindowLongPtrW(hwnd, GWL_STYLE, WS_POPUP | WS_VISIBLE);
        SetWindowPos(hwnd, HWND_TOP,
                     mi.rcMonitor.left, mi.rcMonitor.top,
                     mi.rcMonitor.right - mi.rcMonitor.left,
                     mi.rcMonitor.bottom - mi.rcMonitor.top,
                     SWP_FRAMECHANGED | SWP_NOOWNERZORDER);

        g_adjustingAspect = false;

        // 去掉 DWM 画的 1px 边框（否则全屏四周会有一条白边）
        int borderNone = (int)0xFFFFFFFE;   // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, &borderNone, sizeof(borderNone));

        // 全屏不要圆角（否则四角露背景）
        int cornerNone = 1;   // DWMWCP_DONOTROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, &cornerNone, sizeof(cornerNone));


        // 全屏时彻底关掉旧的圆形 HUD 齿轮
        ML_SetGearEnabled(0);

        ResizeVideo();       // 进入全屏后立刻按整屏重新居中
    }
    else
    {
        // 先复位置，后面的 SetWindowPos/SWP_FRAMECHANGED 触发的 WM_NCCALCSIZE
        // 才会按"窗口模式"把左右/下边框补掉（否则画面会一直缩在边框里，直到下次改窗口大小）
        g_fullscreen = false;

        SetWindowLongPtrW(hwnd, GWL_STYLE, g_prevStyle);
        SetWindowPlacement(hwnd, &g_prevPlacement);
        SetWindowPos(hwnd, nullptr, 0, 0, 0, 0,
                     SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER);

        // 退出全屏恢复窗口圆角
        int borderDefault = (int)0xFFFFFFFF;   // DWMWA_COLOR_DEFAULT：退出全屏恢复系统边框
        DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, &borderDefault, sizeof(borderDefault));
        int cornerRound = 2;   // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, &cornerRound, sizeof(cornerRound));
    }

    if (g_menu)
    {
        ShowWindow(g_menu, SW_SHOW);
        PositionMenuButton();
    }

    ResizeVideo();
}

// ---------------- 窗口过程 ----------------

// ---------------- 强制 DWM 合成（HDR 白闪的实验性规避） ----------------
// HDR 下偶发的「整屏过白一帧」怀疑来自 DWM 的独立翻转 / MPO：
// 全屏或最大化时 DWM 可以把我们的交换链提升成扫描输出平面，提升/降级的过渡帧
// 与纯合成路径的色彩/亮度处理不一致。这里放一个 1x1、alpha=1/255、鼠标穿透的
// 置顶窗口：DWM 每帧都必须合成它，于是串流窗口不再被提升为独立平面
// （社区做法 ForceComposedFlip：alpha 不能是 0，全透明会被 DWM 优化掉）。
// 默认开启（HDR 会话时由 C# 通过 SUI_SetComposedLock 打开）。想关掉：
// 在 %LOCALAPPDATA%\MoonlightForPC\ 放一个 no-force-composed 文件，
// 或设环境变量 MOONLIGHT_FORCE_COMPOSED=0。
static HWND g_composedLock = nullptr;
static bool g_composedLockWanted = false;
static const UINT_PTR kComposedTimerId = 11;

static bool ComposedLockSuppressed()
{
    wchar_t env[8] = {};
    if (GetEnvironmentVariableW(L"MOONLIGHT_FORCE_COMPOSED", env, 8) > 0 && env[0] == L'0')
    {
        return true;
    }

    wchar_t localAppData[MAX_PATH] = {};
    if (GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH) > 0)
    {
        std::wstring mark = std::wstring(localAppData) + L"\\MoonlightForPC\\no-force-composed";
        if (GetFileAttributesW(mark.c_str()) != INVALID_FILE_ATTRIBUTES)
        {
            return true;
        }
    }

    return false;
}

static void AssertComposedLock()
{
    if (!g_composedLock)
    {
        return;
    }

    SetWindowPos(g_composedLock, HWND_TOPMOST, 0, 0, 1, 1,
                 SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
}

static void EnsureComposedLock()
{
    if (g_composedLock || !g_composedLockWanted || ComposedLockSuppressed())
    {
        return;
    }

    static bool registered = false;
    if (!registered)
    {
        WNDCLASSEXW wc = {};
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = DefWindowProcW;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = L"MoonlightComposedLock";
        RegisterClassExW(&wc);
        registered = true;
    }

    g_composedLock = CreateWindowExW(
        WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE,
        L"MoonlightComposedLock", L"", WS_POPUP,
        0, 0, 1, 1, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!g_composedLock)
    {
        Diag("composed lock 创建失败 err=%lu", GetLastError());
        return;
    }

    // alpha 必须是 1/255：0（全透明）会被 DWM 优化掉，等于没放
    SetLayeredWindowAttributes(g_composedLock, 0, 1, LWA_ALPHA);
    ShowWindow(g_composedLock, SW_SHOWNOACTIVATE);
    AssertComposedLock();

    Diag("composed lock 已启用（强制 DWM 合成，1x1 topmost alpha=1）");
}

static void DestroyComposedLock()
{
    if (g_composedLock)
    {
        DestroyWindow(g_composedLock);
        g_composedLock = nullptr;
    }
}

// C# 在打开/关闭 HDR 输出时同步调用：只有 HDR 会话才需要强制合成
// （SDR 下独立翻转的两条路径转换一致，不会闪，没必要加延迟）。
extern "C" __declspec(dllexport) void SUI_SetComposedLock(int enabled)
{
    g_composedLockWanted = (enabled != 0);
    Diag("SUI_SetComposedLock: %d（抑制=%d）", enabled, ComposedLockSuppressed() ? 1 : 0);

    if (!g_composedLockWanted)
    {
        DestroyComposedLock();
        return;
    }

    // 串流窗口还没建（SetHdrOutput 常在建窗之前调）：只记下意愿，
    // 等 SUI_Create 里 EnsureComposedLock 再真正创建，别在主窗口阶段挂顶层置顶窗口。
    if (!g_win)
    {
        return;
    }

    EnsureComposedLock();
    if (g_composedLock && g_win)
    {
        SetTimer(g_win, kComposedTimerId, 500, nullptr);
        AssertComposedLock();
    }
}

// ---------------- 重连/状态遮罩（原生 layered 窗口，盖在视频之上） ----------------
static HWND g_statusWin = nullptr;
static std::wstring g_statusText;
static int g_spinAngle = 0;
static const UINT_PTR kStatusSpinTimerId = 9;
static const UINT kStatusSpinTimerMs = 16;

// 轻提示（toast）：画面中下方一条半透明圆角横幅，不压暗画面。
// 用于「HDR 不受支持，已切到 SDR」这类一次性告知。
static std::wstring g_toastText;
static unsigned long long g_toastUntilTick = 0;
static const UINT_PTR kToastTimerId = 10;
static const UINT kToastTimerMs = 16;      // 16ms：够平滑地做淡入淡出
static int g_toastAlpha = 0;               // 当前不透明度 0..255（淡入/淡出用）
static const int kToastAlphaMax = 235;
static const int kToastFadeStep = 26;      // 每拍变化量（约 150ms 淡入/淡出）
static const int kToastFadeOutMs = 420;    // 到期前多久开始淡出
// 顶层分层窗口用 UpdateLayeredWindow（32 位预乘 ARGB）而不是色键：
// 色键抠图是二值匹配，抗锯齿的圆角边缘永远抠不干净（边缘毛刺），
// 而 32 位 alpha 表面能给出真正的半透明圆角。
static const int kOverlayStatusAlpha = 170;
static int g_overlayAlpha = 0;                  // 0..255，每帧写进 BLENDFUNCTION
static int g_overlayX = 0, g_overlayY = 0;      // 屏幕坐标，由 LayoutStatusOverlay 算
static int g_overlayW = 100, g_overlayH = 100;

struct LayeredSurface
{
    HDC dc = nullptr;
    HBITMAP bmp = nullptr;
    HGDIOBJ old = nullptr;
    void* bits = nullptr;
    int w = 0;
    int h = 0;
};

static LayeredSurface s_layer;

static void ReleaseLayeredSurface()
{
    if (s_layer.dc)
    {
        if (s_layer.old) { SelectObject(s_layer.dc, s_layer.old); }
        if (s_layer.bmp) { DeleteObject(s_layer.bmp); }
        DeleteDC(s_layer.dc);
    }
    s_layer = {};
}

static bool EnsureLayeredSurface(HDC refDc, int w, int h)
{
    if (w <= 0) { w = 1; }
    if (h <= 0) { h = 1; }

    if (s_layer.dc && s_layer.w == w && s_layer.h == h)
    {
        return true;
    }

    ReleaseLayeredSurface();

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = w;
    bi.bmiHeader.biHeight = -h;      // 自上而下
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    HDC mem = CreateCompatibleDC(refDc);
    void* bits = nullptr;
    HBITMAP bmp = mem ? CreateDIBSection(mem, &bi, DIB_RGB_COLORS, &bits, nullptr, 0) : nullptr;
    if (!mem || !bmp || !bits)
    {
        if (bmp) { DeleteObject(bmp); }
        if (mem) { DeleteDC(mem); }
        return false;
    }

    s_layer.dc = mem;
    s_layer.bmp = bmp;
    s_layer.old = SelectObject(mem, bmp);
    s_layer.bits = bits;
    s_layer.w = w;
    s_layer.h = h;
    return true;
}

// 状态遮罩用「子窗口 + 整窗 alpha」：子窗口随主窗口自动跟随，坐标就是客户区坐标，
// 不会像顶层弹窗那样去和 DPI/窗口位置打架。
static void SetOverlayAlpha(HWND hwnd, int alpha)
{
    if (!hwnd)
    {
        return;
    }

    if (alpha < 0) { alpha = 0; }
    if (alpha > 255) { alpha = 255; }
    SetLayeredWindowAttributes(hwnd, 0, (BYTE)alpha, LWA_ALPHA);
}

static bool StatusModeIsToast()
{
    return g_statusText.empty() && !g_toastText.empty() &&
           GetTickCount64() < g_toastUntilTick;
}

// ---------------- GDI+（画抗锯齿转圈） ----------------
static ULONG_PTR g_gdiplusToken = 0;
static bool g_gdiplusReady = false;

static void EnsureGdiplus()
{
    if (g_gdiplusReady)
    {
        return;
    }

    Gdiplus::GdiplusStartupInput input;
    if (Gdiplus::GdiplusStartup(&g_gdiplusToken, &input, nullptr) == Gdiplus::Ok)
    {
        g_gdiplusReady = true;
    }
}

// ---------------- Win11 开机转圈字体（Segoe Boot Semilight） ----------------
// 字体里 U+E100..U+E176 是 119 帧旋转环，逐帧切换就是系统同款转圈动画
static bool g_bootFontChecked = false;
static bool g_bootFontOk = false;
static HFONT g_bootFont = nullptr;
static int g_spinTick = 0;

static void EnsureBootFont()
{
    if (g_bootFontChecked)
    {
        return;
    }

    g_bootFontChecked = true;

    WCHAR exePath[MAX_PATH] = {};
    if (GetModuleFileNameW(nullptr, exePath, MAX_PATH) == 0)
    {
        return;
    }

    WCHAR* slash = wcsrchr(exePath, L'\\');
    if (!slash)
    {
        return;
    }

    *slash = 0;
    std::wstring fontPath = std::wstring(exePath) + L"\\segoe_slboot.ttf";

    if (GetFileAttributesW(fontPath.c_str()) == INVALID_FILE_ATTRIBUTES)
    {
        return;
    }

    // FR_PRIVATE：只对本进程生效，不写系统字体目录
    if (AddFontResourceExW(fontPath.c_str(), FR_PRIVATE, nullptr) > 0)
    {
        g_bootFontOk = true;
        g_bootFont = CreateFontW(-44, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                                 DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                                 CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe Boot Semilight");
    }
}

/// <summary>GDI+ 抗锯齿渐变弧（字体不可用时的后备）。</summary>
static void PaintSpinnerOn(Gdiplus::Graphics& g, int cx, int cy, int r)
{
    if (!g_gdiplusReady)
    {
        return;
    }

    g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);

    const int segs = 40;
    const float totalSweep = 280.0f;
    const float step = totalSweep / segs;

    for (int i = 0; i < segs; i++)
    {
        // t: 0 = 拖尾（几乎透明） → 1 = 头部（全亮）
        const float t = (float)i / (segs - 1);
        const int alpha = 30 + (int)(225.0f * t);

        Gdiplus::Pen pen(Gdiplus::Color((BYTE)alpha, 235, 238, 245), 3.0f);
        pen.SetStartCap(Gdiplus::LineCapRound);
        pen.SetEndCap(Gdiplus::LineCapRound);

        const float start = (float)g_spinAngle + i * step;
        g.DrawArc(&pen, (Gdiplus::REAL)(cx - r), (Gdiplus::REAL)(cy - r),
                  (Gdiplus::REAL)(r * 2), (Gdiplus::REAL)(r * 2), start, step);
    }
}

// 实现在下面（PaintStatus 之前要能引用）
static void LayoutStatusOverlay();
static void PaintStatus();

static void PaintStatus()
{
    if (!g_statusWin) { return; }

    PAINTSTRUCT ps = {};
    HDC target = BeginPaint(g_statusWin, &ps);

    RECT rc = {};
    GetClientRect(g_statusWin, &rc);

    // 双缓冲：DC/位图缓存复用（每帧重建位图会明显掉帧）
    static HDC s_bufDc = nullptr;
    static HBITMAP s_bufBmp = nullptr;
    static HGDIOBJ s_bufOld = nullptr;
    static int s_bufW = 0;
    static int s_bufH = 0;

    if (!s_bufDc || s_bufW != rc.right || s_bufH != rc.bottom)
    {
        if (s_bufDc)
        {
            SelectObject(s_bufDc, s_bufOld);
            DeleteObject(s_bufBmp);
            DeleteDC(s_bufDc);
        }

        s_bufDc = CreateCompatibleDC(target);
        s_bufBmp = CreateCompatibleBitmap(target, rc.right > 0 ? rc.right : 1, rc.bottom > 0 ? rc.bottom : 1);
        s_bufOld = SelectObject(s_bufDc, s_bufBmp);
        s_bufW = rc.right;
        s_bufH = rc.bottom;
    }

    HDC dc = s_bufDc;

    HBRUSH bg = CreateSolidBrush(RGB(12, 14, 20));
    FillRect(dc, &rc, bg);
    DeleteObject(bg);

    if (!g_statusText.empty())
    {
        EnsureGdiplus();

        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, RGB(235, 238, 245));
        HFONT font = CreateFontW(-22, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                                 DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                                 CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
        HGDIOBJ oldFont = SelectObject(dc, font);

        // 多行文本时 DT_VCENTER 不生效：先量出文字高度
        RECT measure = rc;
        DrawTextW(dc, g_statusText.c_str(), -1, &measure,
                  DT_CENTER | DT_WORDBREAK | DT_CALCRECT);

        const int textH = measure.bottom - measure.top;
        const int ringR = 22;      // 转圈半径
        const int ringGap = 20;    // 圈与文字间距

        // 圈 + 文字整体垂直居中
        const int totalH = textH + ringGap + ringR * 2;
        const int top = (rc.bottom - totalH) / 2;
        const int cx = rc.right / 2;
        const int cy = top + ringR;

        // 优先用 Win11 开机转圈字体（逐帧字形），不可用时回退 GDI+ 弧
        EnsureBootFont();
        if (g_bootFontOk && g_bootFont)
        {
            HGDIOBJ oldBoot = SelectObject(dc, g_bootFont);
            SetTextColor(dc, RGB(235, 238, 245));

            // 119 帧；约 60fps，每拍 1 帧 → 约 2 秒一圈（与系统开机观感一致）
            const int frame = g_spinTick % 119;
            WCHAR glyph[2] = { (WCHAR)(0xE100 + frame), 0 };

            RECT gr = { cx - ringR * 2, cy - ringR * 2, cx + ringR * 2, cy + ringR * 2 };
            DrawTextW(dc, glyph, 1, &gr, DT_CENTER | DT_VCENTER | DT_SINGLELINE);

            SelectObject(dc, oldBoot);
        }
        else
        {
            Gdiplus::Graphics g(dc);
            PaintSpinnerOn(g, cx, cy, ringR);
        }

        RECT box = rc;
        box.top = cy + ringR + ringGap;
        box.bottom = box.top + textH;

        DrawTextW(dc, g_statusText.c_str(), -1, &box, DT_CENTER | DT_WORDBREAK);

        SelectObject(dc, oldFont);
        DeleteObject(font);
    }

    // 一次性提交内存缓冲
    BitBlt(target, 0, 0, rc.right, rc.bottom, dc, 0, 0, SRCCOPY);

    EndPaint(g_statusWin, &ps);
}

static LRESULT CALLBACK StatusProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg)
    {
    case WM_PAINT:
        PaintStatus();
        return 0;

    case WM_ERASEBKGND:
        return 1;

    case WM_TIMER:
        if (wp == kStatusSpinTimerId)
        {
            g_spinAngle = (g_spinAngle + 11) % 360;
            g_spinTick++;
            InvalidateRect(hwnd, nullptr, FALSE);
            return 0;
        }
        if (wp == kToastTimerId)
        {
            if (g_toastText.empty())
            {
                KillTimer(hwnd, kToastTimerId);
                return 0;
            }

            const unsigned long long now = GetTickCount64();
            const bool fadingOut = now + kToastFadeOutMs >= g_toastUntilTick;

            if (fadingOut)
            {
                // 淡出：减到 0 再收起；如果还有状态遮罩，交回给状态遮罩
                g_toastAlpha -= kToastFadeStep;
                if (g_toastAlpha <= 0)
                {
                    g_toastAlpha = 0;
                    g_toastText.clear();
                    KillTimer(hwnd, kToastTimerId);
                    if (g_statusText.empty())
                    {
                        ShowWindow(hwnd, SW_HIDE);
                    }
                    else
                    {
                        SetOverlayAlpha(hwnd, 170);
                        LayoutStatusOverlay();
                    }
                    return 0;
                }

                SetOverlayAlpha(hwnd, g_toastAlpha);
                LayoutStatusOverlay();   // alpha 变了要重排：胶囊淡入时一起上滑
            }
            else if (g_toastAlpha < kToastAlphaMax)
            {
                // 淡入：逐帧升到目标不透明度
                g_toastAlpha += kToastFadeStep;
                if (g_toastAlpha > kToastAlphaMax)
                {
                    g_toastAlpha = kToastAlphaMax;
                }
                SetOverlayAlpha(hwnd, g_toastAlpha);
                LayoutStatusOverlay();   // 同上：淡入过程中同步滑动位置并重绘
            }

            return 0;
        }
        break;

    default:
        break;
    }

    return DefWindowProcW(hwnd, msg, wp, lp);
}

static void EnsureStatusWindow()
{
    // 遮罩是串流窗口的子窗口，父窗口销毁时会跟着销毁。
    // 这里必须校验句柄还有效，否则第二次开串流会拿着已销毁的 HWND，遮罩永远不显示。
    if (g_statusWin)
    {
        if (IsWindow(g_statusWin))
        {
            return;
        }

        Diag("EnsureStatusWindow: stale hwnd %p, recreate", (void*)g_statusWin);
        g_statusWin = nullptr;
    }

    static bool classRegistered = false;
    if (!classRegistered)
    {
        WNDCLASSEXW wc = {};
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = StatusProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
        wc.lpszClassName = L"MoonlightStatusOverlay";
        RegisterClassExW(&wc);
        classRegistered = true;
    }

    if (!g_win)
    {
        return;
    }

    // 用「顶层分层弹窗 + owner=主窗口」而不是 WS_CHILD：
    // 分层子窗口在 Win11 上画出来的内容常常被父窗口绘制盖掉（toast/遮罩整块不显示），
    // 顶层 layered 窗口 + LWA_COLORKEY 是唯一稳定的做法。
    // owner 关系保证主窗口最小化/销毁时它跟着走，位置在 LayoutStatusOverlay 里按屏幕坐标同步。
    g_statusWin = CreateWindowExW(
        WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE,
        L"MoonlightStatusOverlay", L"",
        WS_CHILD | WS_CLIPSIBLINGS,
        0, 0, 100, 100, g_win, nullptr, GetModuleHandleW(nullptr), nullptr);

    if (g_statusWin)
    {
        // 整窗半透明：既能看清下面定格的画面，又能压暗它
        SetOverlayAlpha(g_statusWin, 170);
    }
}

static void LayoutStatusOverlay()
{
    if (!g_statusWin || !g_win) { return; }

    RECT cr = {};
    GetClientRect(g_win, &cr);

    const int w = cr.right - cr.left;
    const int inset = GetCaptionInset(g_win);
    const int h = (cr.bottom - cr.top) - inset;

    // 窗口最小化/还没布局时客户区为 0：此时别把遮罩缩成 0 尺寸（否则看着就像"没有遮罩"）
    if (w < 4 || h < 4)
    {
        return;
    }

    // 子窗口坐标相对父客户区；HWND_TOP 遮罩压在视频子窗口之上。
    // 最大化时从标题栏按钮下沿开始，避免半透明遮罩压暗按钮底部。
    SetWindowPos(g_statusWin, HWND_TOP, cr.left, cr.top + inset, w, h,
                 SWP_NOACTIVATE | SWP_SHOWWINDOW);
    InvalidateRect(g_statusWin, nullptr, TRUE);
}

LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    // 焦点在父窗口时系统把滚轮发到这里。仅当消息屏幕坐标（有符号）下的窗口正是视频子窗口才转交一次；
    // 标题栏、黑色留边和本地浮层保持原处理，子窗口处理后直接返回，不会反向转发。
    if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
    {
        POINT pt = { GET_X_LPARAM(lp), GET_Y_LPARAM(lp) };
        const HWND video = FindWindowExW(hwnd, nullptr, L"MoonlightChildVideoWin32", nullptr);
        if (video && WindowFromPoint(pt) == video)
        {
            return SendMessageW(video, msg, wp, lp);
        }
    }

    switch (msg)
    {
    case WM_SIZING:
    {
        // 按当前视频比例锁死窗口比例，缩放时不再出现黑边
        if (g_aspectW <= 0 || g_aspectH <= 0)
        {
            return TRUE;
        }

        RECT* r = (RECT*)lp;

        // 边框 + 标题栏占用的尺寸（实测，不要用 AdjustWindowRect 估）
        int frameW = 0;
        int frameH = 0;
        GetNonClientSize(hwnd, &frameW, &frameH);

        int clientW = (r->right - r->left) - frameW;
        int clientH = (r->bottom - r->top) - frameH;
        if (clientW < 64) { clientW = 64; }
        if (clientH < 64) { clientH = 64; }

        const double target = (double)g_aspectW / (double)g_aspectH;
        int newW = clientW;
        int newH = clientH;

        switch (wp)
        {
        case WMSZ_LEFT:
        case WMSZ_RIGHT:
            newH = (int)(clientW / target);
            break;

        case WMSZ_TOP:
        case WMSZ_BOTTOM:
            newW = (int)(clientH * target);
            break;

        default:   // 四个角：按超出较少的一边收敛
            if ((double)clientW / (double)clientH > target)
            {
                newW = (int)(clientH * target);
            }
            else
            {
                newH = (int)(clientW / target);
            }
            break;
        }

        if (newW < 64) { newW = 64; }
        if (newH < 64) { newH = 64; }

        const int winW = newW + frameW;
        const int winH = newH + frameH;

        switch (wp)
        {
        case WMSZ_LEFT:
        case WMSZ_TOPLEFT:
        case WMSZ_BOTTOMLEFT:
            r->left = r->right - winW;
            break;
        default:
            r->right = r->left + winW;
            break;
        }

        switch (wp)
        {
        case WMSZ_TOP:
        case WMSZ_TOPLEFT:
        case WMSZ_TOPRIGHT:
            r->top = r->bottom - winH;
            break;
        default:
            r->bottom = r->top + winH;
            break;
        }

        return TRUE;
    }

    case WM_SIZE:
        if (wp == SIZE_MINIMIZED) ML_PointerWindowChanged(0);
        // 全屏时窗口必须正好铺满显示器：任何路径（含异步的 SetVideoAspect / 外部 resize）
        // 想把窗口改小都在这里被拉回来，否则下面会露出桌面。
        if (g_fullscreen)
        {
            MONITORINFO mi = { sizeof(mi) };
            GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTOPRIMARY), &mi);
            RECT wr = {};
            GetWindowRect(hwnd, &wr);
            const int mw = mi.rcMonitor.right - mi.rcMonitor.left;
            const int mh = mi.rcMonitor.bottom - mi.rcMonitor.top;
            if (wr.left != mi.rcMonitor.left || wr.top != mi.rcMonitor.top ||
                (wr.right - wr.left) != mw || (wr.bottom - wr.top) != mh)
            {
                SetWindowPos(hwnd, HWND_TOP, mi.rcMonitor.left, mi.rcMonitor.top, mw, mh,
                             SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        CenterFollowWindow();

        if (g_fullscreen)
        {
            MONITORINFO smi = { sizeof(smi) };
            GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTOPRIMARY), &smi);
            RECT swr = {}, scr = {};
            GetWindowRect(hwnd, &swr);
            GetClientRect(hwnd, &scr);
            Diag("WM_SIZE 全屏: window=%dx%d@%d,%d client=%dx%d monitor=%dx%d",
                 (int)(swr.right - swr.left), (int)(swr.bottom - swr.top), (int)swr.left, (int)swr.top,
                 (int)scr.right, (int)scr.bottom,
                 (int)(smi.rcMonitor.right - smi.rcMonitor.left), (int)(smi.rcMonitor.bottom - smi.rcMonitor.top));
        }

        // 兜底：非交互式改变尺寸（脚本、最大化切换等）也把客户区收敛到视频比例
        if (!g_adjustingAspect && g_aspectW > 0 && g_aspectH > 0 && !g_fullscreen && !IsZoomed(g_win))
        {
            RECT crc = {};
            GetClientRect(g_win, &crc);
            if (crc.right > 64 && crc.bottom > 16)
            {
                const int wantH = (int)(crc.right * (double)g_aspectH / (double)g_aspectW);
                if (abs(wantH - crc.bottom) > 1)
                {
                    int fw = 0;
                    int fh = 0;
                    GetNonClientSize(g_win, &fw, &fh);

                    g_adjustingAspect = true;
                    SetWindowPos(g_win, nullptr, 0, 0, crc.right + fw, wantH + fh,
                                 SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                    g_adjustingAspect = false;
                }
            }
        }

        ResizeVideo();
        HudMoveNow();
        if (g_moveCallback) { g_moveCallback(); }   // 缩放时也让面板实时跟随
        // (性能卡片已移除)
        PositionMenuButton();
        if (g_statusWin && IsWindowVisible(g_statusWin)) { LayoutStatusOverlay(); }
        return 0;

    case WM_TIMER:
        if (wp == kComposedTimerId)
        {
            // 每 500ms 重新断言 topmost：别的置顶窗口/全屏应用会把它压下去，压下去就失效了
            AssertComposedLock();
            return 0;
        }

        if (wp == kMenuTimerId && g_menu)
        {
            // 曲线吸附：ease-out cubic —— 起步快、收尾慢，位置由时间连续算出，不会顿
            if (g_snapAnimating)
            {
                const ULONGLONG elapsed = GetTickCount64() - g_snapStartTick;
                double t = (double)elapsed / (double)kSnapDurationMs;
                if (t > 1.0) { t = 1.0; }

                const double inv = 1.0 - t;
                const double ease = 1.0 - inv * inv * inv;   // ease-out cubic

                // 三次贝塞尔：P0 -> P1 -> P2 -> P3（起点方向接近 + 终点沿边滑入）
                const double u = 1.0 - ease;
                const double w0 = u * u * u;
                const double w1 = 3.0 * u * u * ease;
                const double w2 = 3.0 * u * ease * ease;
                const double w3 = ease * ease * ease;
                g_menuX = (int)(w0 * g_snapStartX + w1 * g_snapCtrl1X + w2 * g_snapCtrl2X + w3 * g_snapTargetX);
                g_menuY = (int)(w0 * g_snapStartY + w1 * g_snapCtrl1Y + w2 * g_snapCtrl2Y + w3 * g_snapTargetY);

                if (t >= 1.0)
                {
                    g_menuX = g_snapTargetX;
                    g_menuY = g_snapTargetY;
                    g_snapAnimating = false;
                    if (g_snapToHide)
                    {
                        g_snapToHide = false;
                        g_menuHidden = true;
                        SetLayeredWindowAttributes(g_menu, 0, 120, LWA_ALPHA);
                        KillTimer(hwnd, kMenuTimerId);
                    }
                    // 否则不 KillTimer：继续跑，负责 2 秒后的半隐藏
                }
                SetWindowPos(g_menu, HWND_TOP, g_menuX, g_menuY, g_menuSize, g_menuSize, SWP_NOACTIVATE);
            }

            // 贴边无操作 2 秒 → 半隐藏
            {
                static ULONGLONG lastProbe = 0;
                const ULONGLONG now = GetTickCount64();
                if (now - lastProbe > 1000)
                {
                    lastProbe = now;
                    Diag("menu timer: hidden=%d dragging=%d anim=%d idle=%llu",
                         g_menuHidden ? 1 : 0, g_menuDragging ? 1 : 0,
                         g_snapAnimating ? 1 : 0, (unsigned long long)(now - g_menuLastActive));
                }
            }

            if (!g_menuHidden && !g_menuDragging && !g_snapAnimating &&
                GetTickCount64() - g_menuLastActive > 2000)
            {
                HideMenuToEdge();
            }
        }
        return 0;

    case WM_MOVE:
        ML_PointerWindowChanged(1);
        HudMoveNow();   // 性能栏立即跟随（比等下一帧 HudDraw 更跟手）
        PositionMenuButton();
        CenterFollowWindow();
        // (性能卡片已移除)   // 性能卡片跟随窗口实时定位
        if (g_moveCallback) { g_moveCallback(); }   // 通知 C# 重新定位控制面板
        break;

    case WM_ACTIVATE:
        if (LOWORD(wp) == WA_INACTIVE) ML_PointerWindowChanged(0);
        // composed lock（实验性）：串流窗口在前台时才需要置顶，切走就藏起来，
        // 免得这个 1x1 置顶窗口干扰别的全屏应用。
        if (g_composedLock)
        {
            if (LOWORD(wp) != WA_INACTIVE)
            {
                ShowWindow(g_composedLock, SW_SHOWNOACTIVATE);
                AssertComposedLock();
            }
            else
            {
                ShowWindow(g_composedLock, SW_HIDE);
            }
        }
        // 性能栏始终置顶：焦点切走后也要保持可见（用户要求），不再随激活状态降级
        // (性能卡片已移除)
        PositionMenuButton();
        CenterFollowWindow();
        // (性能卡片已移除)
        if (g_moveCallback) { g_moveCallback(); }
        break;

    case WM_SETCURSOR:
        // 光标只由「视频子窗口」自己设置（它的 WM_SETCURSOR 会应用远程光标）。
        // 外层窗口一律交回 DefWindowProc：边框/标题栏用系统本地光标，
        // 避免两边同时 SetCursor 造成远程/本地光标高频闪烁。
        break;

    case WM_ERASEBKGND:
    {
        // 全屏（WS_POPUP）上材质不渲染，必须自己填窗口背景色，否则黑边是纯黑
        // 有材质且不是全屏时不画背景：让 DWM 的 Mica/丙烯酸透出来；
        if (g_backdropKind < 3 && !g_fullscreen)
        {
            return 1;
        }

        PAINTSTRUCT ps = {};
        auto dc = BeginPaint(hwnd, &ps);
        RECT rc = {};
        GetClientRect(hwnd, &rc);
        HBRUSH bg = CreateSolidBrush(RGB(32, 32, 32));   // 窗口背景色，和标题栏/主界面一致
        FillRect(dc, &rc, bg);
        DeleteObject(bg);
        EndPaint(hwnd, &ps);
        return 1;
    }

    case WM_CLOSE:
        ML_PointerWindowChanged(0);
        g_closed = true;
        ShowWindow(hwnd, SW_HIDE);
        return 0;

    case WM_DESTROY:
        Diag("WM_DESTROY: reset status overlay (hwnd=%p)", (void*)g_statusWin);
        DestroyComposedLock();
        g_statusWin = nullptr;   // 子窗口随父窗口销毁，句柄作废
        g_statusText.clear();
        g_spinTick = 0;
        g_win = nullptr;
        return 0;

    default:
        break;
    }

    return DefWindowProcW(hwnd, msg, wp, lp);
}

}  // namespace

// 窗口材质：主窗口用 WinUI 的 MicaBackdrop/DesktopAcrylicBackdrop，串流窗口是原生窗口，
// 这里按同一个选项设置 DWMWA_SYSTEMBACKDROP_TYPE，两边的标题栏材质才一致。
// 窗口材质：主窗口是 WinUI 窗口，标题栏是它自绘的纯色 #202020（Mica 只体现在正文区）。
// 串流窗口是原生窗口，如果只设 DWMWA_SYSTEMBACKDROP_TYPE，标题栏会带 Mica  tints，
// 看着比主窗口亮，两边对不上。这里统一：材质设 NONE + 标题栏颜色钉成 #202020。
// 窗口材质：串流窗口用系统深色标题栏（和 WinUI 主窗口的标题栏一致）。
// 之前开着 Mica，深色壁纸下标题栏会带一点点 tints，比主窗口亮 2~7 个色阶；
// 这里关掉材质，交给 DWM 画标准深色标题栏（active/inactive 的明暗也和系统一致）。
// 窗口材质：跟主窗口用同一个选项（0=Mica 1=Mica Alt 2=Acrylic 3=无）。
// 主窗口走 WinUI 的 MicaBackdrop/DesktopAcrylicBackdrop，串流窗口是原生窗口，
// 用 DWMWA_SYSTEMBACKDROP_TYPE 设同一种材质，标题栏观感才一致。
static void ApplyBackdropMaterial(HWND hwnd, int kind)
{
    int type = 2;   // DWMSBT_MAINWINDOW = Mica
    switch (kind)
    {
    case 0: type = 2; break;   // Mica
    case 1: type = 4; break;   // Mica Alt (DWMSBT_TABBEDWINDOW)
    case 2: type = 3; break;   // Acrylic (DWMSBT_TRANSIENTWINDOW)
    default: type = 1; break;  // DWMSBT_NONE
    }

    DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, &type, sizeof(type));

    g_backdropKind = (kind >= 0 && kind <= 3) ? kind : 0;

    // 让材质铺满整个窗口（含客户区），视频没盖住的地方（黑边/首帧前）才看得到材质
    MARGINS margins = {};
    if (g_backdropKind < 3)
    {
        margins.cxLeftWidth = -1;
        margins.cxRightWidth = -1;
        margins.cyTopHeight = -1;
        margins.cyBottomHeight = -1;
    }

    DwmExtendFrameIntoClientArea(hwnd, &margins);

    // 让客户区立刻重绘一次（背景的取/不取会变）
    InvalidateRect(hwnd, nullptr, TRUE);
}

extern "C" __declspec(dllexport) void SUI_SetBackdrop(int kind)
{
    // 调用方会在建窗前下发材质。先记住设置，SUI_Create 在显示窗口之前应用，
    // 不能在客户区尚未有 DWM 材质时就 ShowWindow（会露出默认白色表面）。
    g_backdropKind = (kind >= 0 && kind <= 3) ? kind : 0;
    if (g_win)
    {
        ApplyBackdropMaterial(g_win, g_backdropKind);
    }
}

extern "C" __declspec(dllexport) int SUI_Create(const wchar_t* title, int w, int h)
{
    if (g_win)
    {
        return 0;
    }

    if (title)
    {
        g_title = title;
    }

    static bool registered = false;
    if (!registered)
    {
        WNDCLASSEXW mc = {};
        mc.cbSize = sizeof(mc);
        mc.lpfnWndProc = MenuProc;
        mc.hInstance = GetModuleHandleW(nullptr);
        mc.hCursor = LoadCursor(nullptr, IDC_ARROW);
        mc.lpszClassName = L"MoonlightMenuButton";
        RegisterClassExW(&mc);

        WNDCLASSEXW wc = {};
        wc.cbSize = sizeof(wc);
        wc.style = CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = WndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
        // 黑底：起流/进出全屏时重排露出窗口底色，白底会闪一下（对齐 moonlight-qt）
        wc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);
        wc.lpszClassName = L"MoonlightStreamWindow";
        RegisterClassExW(&wc);
        registered = true;
    }

    // 默认尺寸 = 主屏工作区的 70%（物理像素）
    if (w <= 0 || h <= 0)
    {
        MONITORINFO mi = { sizeof(mi) };
        GetMonitorInfoW(MonitorFromPoint(POINT{0, 0}, MONITOR_DEFAULTTOPRIMARY), &mi);
        w = (int)((mi.rcWork.right - mi.rcWork.left) * 0.7);
        h = (int)((mi.rcWork.bottom - mi.rcWork.top) * 0.7);
        // 按流比例收敛，避免窗口比例不对时出现黑边
        const int fitH = (int)(w * (double)g_aspectH / g_aspectW);
        if (h > fitH) { h = fitH; }
    }

    // 窗口尺寸 = 客户区 + 非客户区（标准原生标题栏）
    RECT rc = { 0, 0, w, h };
    AdjustWindowRect(&rc, WS_OVERLAPPEDWINDOW, FALSE);

    g_closed = false;
    g_fullscreen = false;

    g_win = CreateWindowExW(
        0, L"MoonlightStreamWindow", g_title.c_str(),
        WS_OVERLAPPEDWINDOW,
        CW_USEDEFAULT, CW_USEDEFAULT,
        rc.right - rc.left, rc.bottom - rc.top,
        nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!g_win)
    {
        return -1;
    }

    ML_SetGearEnabled(0);   // 原生窗口模式不再使用 HUD 圆形齿轮
    ApplyBackdrop(g_win);
    // 先配置材质并把客户区扩展进 DWM 材质，同时保持窗口隐藏：
    // CreateWindow 的白色初始表面不能出现在起流的第一帧。
    ApplyBackdropMaterial(g_win, g_backdropKind);

    // 实验性：强制 DWM 合成（见 EnsureComposedLock 的注释），默认靠标记文件开启
    EnsureComposedLock();
    if (g_composedLock)
    {
        SetTimer(g_win, kComposedTimerId, 500, nullptr);
    }

    RECT client = {};
    GetClientRect(g_win, &client);

    const int rc2 = ML_HostChildWin32(g_win, client.right, client.bottom);
    if (rc2 != 0)
    {
        return -3;
    }

    const UINT dpi = GetDpiForWindow(g_win);
    g_menuSize = (int)(44 * dpi / 96);
    if (g_menuSize < 32) { g_menuSize = 32; }

    g_menu = CreateWindowExW(WS_EX_LAYERED, L"MoonlightMenuButton", L"", WS_CHILD | WS_VISIBLE,
                             0, 0, g_menuSize, g_menuSize, g_win, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (g_menu)
    {
        SetLayeredWindowAttributes(g_menu, 0, 140, LWA_ALPHA);
    }

    ResizeVideo();
    PositionMenuButton();
    // 视频子窗口、交换链和 DWM 材质均已就绪，此时再让窗口第一次可见。
    // 首次显示前交换链还没有提交过画面，先提交一张黑帧，避免 DWM 取到未初始化的白色表面。
    ML_ClearToBlack();
    ShowWindow(g_win, SW_SHOW);
    // 隐藏状态下 Present 可能被系统标记为 occluded；显示后再同步提交一次黑帧。
    ML_ClearToBlack();
    Diag("SUI_Create: surface ready, ShowWindow");
    return 0;
}

extern "C" __declspec(dllexport) int SUI_IsClosed(void)
{
    return g_closed ? 1 : 0;
}

extern "C" __declspec(dllexport) void SUI_Destroy(void)
{
    if (g_menu)
    {
        DestroyWindow(g_menu);
        g_menu = nullptr;
    }

    if (g_win)
    {
        DestroyWindow(g_win);
        g_win = nullptr;
    }

    g_closed = false;
}

extern "C" __declspec(dllexport) void SUI_SetFullscreen(int fullscreen)
{
    if (g_win && (fullscreen != 0) != g_fullscreen)
    {
        ToggleFullscreen(g_win);
    }
}

extern "C" __declspec(dllexport) void* SUI_GetHwnd(void)
{
    return g_win;
}

// hud.cpp 导出的 toast（和性能栏同一套分层窗口机制）
extern "C" void HudSetToast(const wchar_t* text, int durationMs);

extern "C" __declspec(dllexport) void SUI_SetStatus(const wchar_t* text)
{
    const std::wstring next = text ? text : L"";

    // 空串 = 收起遮罩：必须无条件执行，不能被下面"文字没变"的短路吞掉
    if (next.empty())
    {
        g_statusText.clear();
        if (g_statusWin)
        {
            KillTimer(g_statusWin, kStatusSpinTimerId);
            ShowWindow(g_statusWin, SW_HIDE);
        }
        return;
    }

    // 文字没变就不重排（C# 会每 200ms 轮询一次阶段）
    if (next == g_statusText && g_statusWin != nullptr && IsWindowVisible(g_statusWin))
    {
        return;
    }

    g_statusText = next;
    EnsureStatusWindow();
    LayoutStatusOverlay();

    if (g_statusWin)
    {
        // 状态遮罩用 170 压暗画面；toast 用 230 保证可读
        SetOverlayAlpha(g_statusWin, StatusModeIsToast() ? 230 : 170);
        SetTimer(g_statusWin, kStatusSpinTimerId, kStatusSpinTimerMs, nullptr);
        Diag("SUI_SetStatus: overlay hwnd=%p visible=%d text-set",
             (void*)g_statusWin, (int)IsWindowVisible(g_statusWin));
    }
    else
    {
        Diag("SUI_SetStatus: overlay hwnd=null (g_win=%p)", (void*)g_win);
    }
}

// 轻提示（toast）改走 hud.cpp 那套分层窗口（和性能栏同一机制）：
// 每帧 UpdateLayeredWindow + 32 位 alpha，能稳定压在视频上，圆角也平滑。
// 状态遮罩窗口只负责连接阶段的"正在启动视频流…"。
extern "C" __declspec(dllexport) void SUI_SetToast(const wchar_t* text, int durationMs)
{
    Diag("SUI_SetToast: len=%d", text ? (int)wcslen(text) : -1);
    HudSetToast(text, durationMs);
}

extern "C" __declspec(dllexport) void SUI_SetVideoReady(int ready)
{
    (void)ready;
}

extern "C" __declspec(dllexport) void SUI_ShowError(const wchar_t* title, const wchar_t* text)
{
    MessageBoxW(g_win, text ? text : L"", title ? title : kStreamTitle, MB_OK | MB_ICONERROR | MB_TOPMOST);
}

extern "C" __declspec(dllexport) void SUI_SetVideoAspect(int width, int height)
{
    if (width > 0 && height > 0)
    {
        g_aspectW = width;
        g_aspectH = height;

        // 比例变了：窗口模式下把客户区收敛到同一比例；**全屏/最大化时不能动窗口**，
        // 否则整屏窗口会被改成流比例（比如 2560x1600 → 2560x1440），下面露出桌面。
        if (g_win && !g_fullscreen && !IsZoomed(g_win))
        {
            RECT rc = {};
            GetClientRect(g_win, &rc);

            if (rc.right > 64 && rc.bottom > 16)
            {
                int frameW = 0;
                int frameH = 0;
                GetNonClientSize(g_win, &frameW, &frameH);

                const int newClientH = (int)(rc.right * (double)g_aspectH / (double)g_aspectW);
                if (newClientH > 16 && newClientH != rc.bottom)
                {
                    g_adjustingAspect = true;
                    SetWindowPos(g_win, nullptr, 0, 0,
                                 rc.right + frameW, newClientH + frameH,
                                 SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                    g_adjustingAspect = false;
                }
            }
        }

        ResizeVideo();
        // (性能卡片已移除)
    }
}
extern "C" __declspec(dllexport) void SUI_SetFollowWindow(void* panel)
{
    g_follow = (HWND)panel;
}

// 串流窗口移动/缩放时同步回调 C#（面板实时跟随，比轮询跟手）
extern "C" __declspec(dllexport) void SUI_SetMoveCallback(void* callback)
{
    g_moveCallback = (MoveCallback)callback;
}
