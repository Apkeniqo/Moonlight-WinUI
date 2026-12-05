// hud.cpp —— 悬浮 HUD（GDI + 分层窗口）
//
// 为什么不用 D2D 画在交换链上：D2D 在 FLIP_SEQUENTIAL 交换链 back buffer 上建 target
// 会返回 E_INVALIDARG（alpha 模式不匹配）。改成独立的分层窗口更稳，也不会被视频盖住
// （分层窗口是视频弹窗的 owned window，永远在它之上）。
//
// 对外接口（mlrender.cpp 调用）：
//   HudInit(void* d3dDevice)                  // 兼容旧签名，内部只建字体
//   HudSetOwner(void* videoHwnd)              // 视频弹窗句柄（owned window 用）
//   HudSetText(text, opacity, x, y)           // x/y 是视频画面像素坐标
//   HudSetGear(x, y, visible)
//   HudTakeGearClick() / HudHitGear(x, y)
//   HudDraw(swapChain, width, height)         // 每帧调用：内容变了才重画

#include <windows.h>
#include <gdiplus.h>
#include <cstdio>
#include <cstdlib>
#include <cstdarg>
#include <string>

#pragma comment(lib, "gdiplus.lib")

namespace {

struct HudState
{
    std::wstring text;
    float opacity = 1.0f;
    int x = 12;
    int y = 12;
    int align = 0;   // 0=左 1=中 2=右
    int gearX = -100;
    int gearY = -100;
    bool gearVisible = false;
};

HudState g_hud;
volatile LONG g_gearClicked = 0;

// 轻提示（toast）：和性能栏共用同一套分层窗口 + 每帧 UpdateLayeredWindow 的机制，
// 所以它能稳定压在视频上、跟着视频窗口移动，并且天然支持淡入淡出。
struct ToastState
{
    std::wstring text;
    unsigned long long startTick = 0;
    unsigned long long untilTick = 0;
    int lastAlpha = -1;
    int lastSlide = -1;
};

ToastState g_toast;
HWND g_toastWnd = nullptr;

bool g_gearDragging2 = false;
bool g_gearMoved2 = false;
POINT g_gearDragStart2 = {};
POINT g_gearPosStart2 = {};

HWND g_owner = nullptr;      // 视频弹窗
HWND g_textWnd = nullptr;    // 文字 HUD
HWND g_gearWnd = nullptr;    // 齿轮
HFONT g_font = nullptr;
HFONT g_iconFont = nullptr;
std::wstring g_lastText;
int g_lastX = -99999, g_lastY = -99999, g_lastGearX = -99999, g_lastGearY = -99999;
bool g_lastGearVisible = false;
bool g_hudVisible = true;
float g_lastOpacity = -1.0f;
int g_lastOriginX = -99999, g_lastOriginY = -99999;   // 视频窗口屏幕原点（移动检测）
int g_lastHudW = 0, g_lastHudH = 0;                   // 上次 HUD 层尺寸（移动时复用）

void HudLog(const char* fmt, ...)
{
    char buf[512] = {};
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);

    // 统一写 %LOCALAPPDATA%\MoonlightForPC\hud.log：安装版在 Program Files，
    // 相对路径的日志会落到 CWD（通常是 System32）而丢失
    char path[MAX_PATH] = {};
    const char* la = getenv("LOCALAPPDATA");
    if (la && la[0])
    {
        sprintf_s(path, sizeof(path), "%s\\MoonlightForPC\\hud.log", la);
    }
    else
    {
        strcpy_s(path, sizeof(path), "hud.log");
    }

    FILE* f = nullptr;
    if (fopen_s(&f, path, "a") == 0 && f)
    {
        SYSTEMTIME st;
        GetLocalTime(&st);
        fprintf(f, "%02d:%02d:%02d %s\n", st.wHour, st.wMinute, st.wSecond, buf);
        fclose(f);
    }
}

void RenderGearHud();
void RenderTextHud();
void UpdateToastAnim();

// toast 定时器：不依赖视频帧也能做淡入淡出（解码/连接阶段没有帧时同样要能显示提示）
static const UINT_PTR kHudToastTimerId = 1;
static const UINT kHudToastTimerMs = 16;

const wchar_t* kHudClass = L"MoonlightHudLayer";

LRESULT CALLBACK HudWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    if (msg == WM_TIMER && wp == kHudToastTimerId)
    {
        UpdateToastAnim();
        return 0;
    }

    if (hwnd == g_gearWnd)
    {
        switch (msg)
        {
        case WM_LBUTTONDOWN:
            HudLog("gear WM_LBUTTONDOWN");
            g_gearDragging2 = true;
            g_gearMoved2 = false;
            GetCursorPos(&g_gearDragStart2);
            g_gearPosStart2.x = g_hud.gearX;
            g_gearPosStart2.y = g_hud.gearY;
            SetCapture(hwnd);
            return 0;

        case WM_MOUSEMOVE:
            if (g_gearDragging2)
            {
                POINT pt;
                GetCursorPos(&pt);
                const int dx = pt.x - g_gearDragStart2.x;
                const int dy = pt.y - g_gearDragStart2.y;
                if (abs(dx) + abs(dy) > 4)
                {
                    g_gearMoved2 = true;
                }

                int nx = g_gearPosStart2.x + dx;
                int ny = g_gearPosStart2.y + dy;
                RECT rc = {};
                GetClientRect(g_owner, &rc);
                nx = (int)max(0, min(nx, (int)rc.right - 40));
                ny = (int)max(0, min(ny, (int)rc.bottom - 40));
                g_hud.gearX = nx;
                g_hud.gearY = ny;
                RenderGearHud();
            }
            return 0;

        case WM_LBUTTONUP:
            if (g_gearDragging2)
            {
                g_gearDragging2 = false;
                ReleaseCapture();

                HudLog("gear up moved=%d", g_gearMoved2 ? 1 : 0);
                if (!g_gearMoved2)
                {
                    InterlockedExchange(&g_gearClicked, 1);
                }
                else
                {
                    // 吸附到最近的边
                    RECT rc = {};
                    GetClientRect(g_owner, &rc);
                    const int margin = 12;
                    const int size = 40;
                    const int right = (int)rc.right;
                    const int bottom = (int)rc.bottom;
                    const int dl = g_hud.gearX;
                    const int dr = right - g_hud.gearX - size;
                    const int dt = g_hud.gearY;
                    const int db = bottom - g_hud.gearY - size;

                    int best = 0;
                    int bestDist = dr;
                    if (dl < bestDist) { bestDist = dl; best = 1; }
                    if (dt < bestDist) { bestDist = dt; best = 2; }
                    if (db < bestDist) { best = 3; }

                    if (best == 0) { g_hud.gearX = right - size - margin; }
                    else if (best == 1) { g_hud.gearX = margin; }
                    else if (best == 2) { g_hud.gearY = margin; }
                    else { g_hud.gearY = bottom - size - margin; }

                    g_hud.gearX = (int)max(margin, min(g_hud.gearX, right - size - margin));
                    g_hud.gearY = (int)max(margin, min(g_hud.gearY, bottom - size - margin));
                    RenderGearHud();
                }
            }
            return 0;

        default:
            break;
        }
    }

    switch (msg)
    {
    case WM_NCHITTEST: return HTTRANSPARENT;   // 鼠标完全穿透到视频窗口
    case WM_ERASEBKGND: return 1;
    default: break;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

void EnsureClass()
{
    static bool registered = false;
    if (registered)
    {
        return;
    }

    WNDCLASSEXW wc = {};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = HudWndProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.hCursor = nullptr;
    wc.hbrBackground = nullptr;
    wc.lpszClassName = kHudClass;
    RegisterClassExW(&wc);
    registered = true;
}

HWND CreateLayerWindow(bool clickable)
{
    EnsureClass();

    DWORD ex = WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
    if (!clickable)
    {
        ex |= WS_EX_TRANSPARENT;
    }

    return CreateWindowExW(
        ex,
        kHudClass, L"",
        WS_POPUP,
        0, 0, 1, 1,
        g_owner, nullptr, GetModuleHandleW(nullptr), nullptr);
}

// GDI 绘制不会写 alpha 通道；分层窗口按 alpha 做命中测试，所以要手动补 255
void FixAlpha(void* bits, int width, int height, float opacity)
{
    auto* px = (unsigned char*)bits;
    if (!px)
    {
        return;
    }

    const int bgAlpha = (int)(255.0f * (opacity < 0 ? 0 : (opacity > 1 ? 1 : opacity)));
    for (int i = 0; i < width * height; i++)
    {
        unsigned char* p = px + i * 4;
        const bool painted = p[0] || p[1] || p[2];
        const bool isText = p[0] > 100 && p[1] > 100 && p[2] > 100;
        p[3] = painted ? (isText ? 255 : (unsigned char)bgAlpha) : 0;
    }
}

void PushLayer(HWND wnd, HDC memDc, HBITMAP bitmap, int width, int height, int screenX, int screenY)
{
    if (!wnd || !memDc || !bitmap)
    {
        return;
    }

    auto screenDc = GetDC(nullptr);
    auto oldBitmap = SelectObject(memDc, bitmap);

    POINT src = { 0, 0 };
    POINT dst = { screenX, screenY };
    SIZE size = { width, height };
    BYTE alpha = (BYTE)(255 * (g_hud.opacity < 0 ? 0 : (g_hud.opacity > 1 ? 1 : g_hud.opacity)));
    BLENDFUNCTION blend = { AC_SRC_OVER, 0, alpha, AC_SRC_ALPHA };

    UpdateLayeredWindow(wnd, screenDc, &dst, &size, memDc, &src, 0, &blend, ULW_ALPHA);

    SelectObject(memDc, oldBitmap);
    ReleaseDC(nullptr, screenDc);
}

void RenderTextHud()
{
    if (!g_textWnd || g_hud.text.empty() || g_owner == nullptr)
    {
        if (g_textWnd)
        {
            ShowWindow(g_textWnd, SW_HIDE);
        }
        return;
    }

    auto screenDc = GetDC(nullptr);
    auto memDc = CreateCompatibleDC(screenDc);
    ReleaseDC(nullptr, screenDc);

    auto oldFont = SelectObject(memDc, g_font);
    RECT calc = { 0, 0, 0, 0 };
    DrawTextW(memDc, g_hud.text.c_str(), -1, &calc, DT_CALCRECT | DT_SINGLELINE | DT_NOPREFIX);
    SelectObject(memDc, oldFont);

    const int padX = 14;
    const int padY = 8;
    const int width = (calc.right - calc.left) + padX * 2;
    const int height = (calc.bottom - calc.top) + padY * 2;

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -height;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    auto bitmap = CreateDIBSection(memDc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!bitmap)
    {
        DeleteDC(memDc);
        return;
    }

    auto oldBitmap = SelectObject(memDc, bitmap);

    HBRUSH bg = CreateSolidBrush(RGB(20, 20, 20));
    auto oldBrush = SelectObject(memDc, bg);
    auto oldPen = SelectObject(memDc, GetStockObject(NULL_PEN));
    RoundRect(memDc, 0, 0, width, height, 16, 16);
    SelectObject(memDc, oldBrush);
    SelectObject(memDc, oldPen);
    DeleteObject(bg);

    SetBkMode(memDc, TRANSPARENT);
    SetTextColor(memDc, RGB(255, 255, 255));
    SelectObject(memDc, g_font);
    RECT textRc = { padX, padY, width - padX, height - padY };
    DrawTextW(memDc, g_hud.text.c_str(), -1, &textRc, DT_SINGLELINE | DT_NOPREFIX | DT_VCENTER);

    FixAlpha(bits, width, height, g_hud.opacity);
    g_lastHudW = width;
    g_lastHudH = height;

    int drawX = g_hud.x;
    if (g_hud.align != 0)
    {
        RECT rc = {};
        GetClientRect(g_owner, &rc);
        const int avail = rc.right - rc.left;
        if (g_hud.align == 1)
        {
            drawX = (avail - width) / 2;
        }
        else
        {
            drawX = avail - width - 16;
        }
        if (drawX < 0) { drawX = 0; }
    }

    POINT origin = { 0, 0 };
    ClientToScreen(g_owner, &origin);
    PushLayer(g_textWnd, memDc, bitmap, width, height, origin.x + drawX, origin.y + g_hud.y);
    ShowWindow(g_textWnd, SW_SHOWNOACTIVATE);

    SelectObject(memDc, oldBitmap);
    DeleteObject(bitmap);
    DeleteDC(memDc);
}

void RenderGearHud()
{
    if (!g_gearWnd)
    {
        return;
    }

    if (!g_hud.gearVisible || g_owner == nullptr)
    {
        ShowWindow(g_gearWnd, SW_HIDE);
        return;
    }

    const int size = 40;

    auto screenDc = GetDC(nullptr);
    auto memDc = CreateCompatibleDC(screenDc);
    ReleaseDC(nullptr, screenDc);

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = size;
    bi.bmiHeader.biHeight = -size;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    auto bitmap = CreateDIBSection(memDc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!bitmap)
    {
        DeleteDC(memDc);
        return;
    }

    auto oldBitmap = SelectObject(memDc, bitmap);

    HBRUSH bg = CreateSolidBrush(RGB(40, 40, 40));
    auto oldBrush = SelectObject(memDc, bg);
    auto oldPen = SelectObject(memDc, GetStockObject(NULL_PEN));
    Ellipse(memDc, 0, 0, size, size);
    SelectObject(memDc, oldBrush);
    SelectObject(memDc, oldPen);
    DeleteObject(bg);

    SetBkMode(memDc, TRANSPARENT);
    SetTextColor(memDc, RGB(255, 255, 255));
    SelectObject(memDc, g_iconFont);
    RECT iconRc = { 0, 8, size, size + 4 };
    DrawTextW(memDc, L"\uE713", -1, &iconRc, DT_SINGLELINE | DT_NOPREFIX | DT_CENTER);

    FixAlpha(bits, size, size, g_hud.opacity);

    POINT origin = { 0, 0 };
    ClientToScreen(g_owner, &origin);
    PushLayer(g_gearWnd, memDc, bitmap, size, size, origin.x + g_hud.gearX, origin.y + g_hud.gearY);
    ShowWindow(g_gearWnd, SW_SHOWNOACTIVATE);

    SelectObject(memDc, oldBitmap);
    DeleteObject(bitmap);
    DeleteDC(memDc);
}

}  // namespace

// ---------------- toast（复用性能栏的分层窗口机制） ----------------
namespace {

ULONG_PTR g_hudGdiplusToken = 0;
bool g_hudGdiplusReady = false;

void EnsureHudGdiplus()
{
    if (g_hudGdiplusReady)
    {
        return;
    }

    Gdiplus::GdiplusStartupInput input;
    if (Gdiplus::GdiplusStartup(&g_hudGdiplusToken, &input, nullptr) == Gdiplus::Ok)
    {
        g_hudGdiplusReady = true;
    }
}

void PushLayerAlpha(HWND wnd, HDC memDc, HBITMAP bitmap, int width, int height,
                    int screenX, int screenY, int alpha)
{
    if (!wnd || !memDc || !bitmap)
    {
        return;
    }

    auto screenDc = GetDC(nullptr);
    auto oldBitmap = SelectObject(memDc, bitmap);

    POINT src = { 0, 0 };
    POINT dst = { screenX, screenY };
    SIZE size = { width, height };
    int a = alpha < 0 ? 0 : (alpha > 255 ? 255 : alpha);
    BLENDFUNCTION blend = { AC_SRC_OVER, 0, (BYTE)a, AC_SRC_ALPHA };

    UpdateLayeredWindow(wnd, screenDc, &dst, &size, memDc, &src, 0, &blend, ULW_ALPHA);

    SelectObject(memDc, oldBitmap);
    ReleaseDC(nullptr, screenDc);
}

// 画面中下方居中的胶囊：GDI+ 画到 32 位预乘 ARGB，边缘天然平滑
void RenderToastHud(int alpha, int slide)
{
    if (!g_toastWnd || !g_owner || g_toast.text.empty())
    {
        return;
    }

    EnsureHudGdiplus();
    if (!g_hudGdiplusReady)
    {
        return;
    }

    auto screenDc = GetDC(nullptr);
    auto memDc = CreateCompatibleDC(screenDc);
    ReleaseDC(nullptr, screenDc);
    if (!memDc)
    {
        return;
    }

    // 用 GDI+ 自己量文字宽度：GDI 的 DT_CALCRECT 比 GDI+ 实际排版窄，
    // 按它算出来的胶囊宽度会让右边被裁掉一截。
    Gdiplus::Font textFont(L"Segoe UI", 20.0f, Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::StringFormat measureFmt;
    measureFmt.SetFormatFlags(Gdiplus::StringFormatFlagsNoWrap);
    Gdiplus::RectF measured(0.0f, 0.0f, 0.0f, 0.0f);
    {
        Gdiplus::Bitmap probe(1, 1, PixelFormat32bppPARGB);
        Gdiplus::Graphics mg(&probe);
        mg.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);
        mg.MeasureString(g_toast.text.c_str(), -1, &textFont,
                         Gdiplus::PointF(0.0f, 0.0f), &measureFmt, &measured);
    }

    const int padX = 26;      // 胶囊两端留白（含半圆半径）
    const int height = 56;
    int width = (int)(measured.Width + 0.5f) + padX * 2 + 8;
    if (width < 260) { width = 260; }
    if (width > 760) { width = 760; }

    RECT ownerRc = {};
    GetClientRect(g_owner, &ownerRc);
    const int vw = (int)ownerRc.right;
    const int vh = (int)ownerRc.bottom;
    if (vw < 64 || vh < 64)
    {
        DeleteDC(memDc);
        return;
    }

    // 绘制表面四周留 2px 透明边距：路径正好贴着位图边界时，
    // 抗锯齿过渡和 1px 描边会被裁在外侧，看着就是"圆角被切了一块"。
    constexpr int kMargin = 2;
    const int surfW = width + kMargin * 2;
    const int surfH = height + kMargin * 2;

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = surfW;
    bi.bmiHeader.biHeight = -surfH;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    auto bitmap = CreateDIBSection(memDc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!bitmap || !bits)
    {
        if (bitmap) { DeleteObject(bitmap); }
        DeleteDC(memDc);
        return;
    }

    auto oldBitmap = SelectObject(memDc, bitmap);
    memset(bits, 0, (size_t)surfW * (size_t)surfH * 4u);

    {
        Gdiplus::Bitmap surface(surfW, surfH, surfW * 4, PixelFormat32bppPARGB, (BYTE*)bits);
        Gdiplus::Graphics g(&surface);
        g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
        g.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);

        const float left = (float)kMargin;
        const float top = (float)kMargin;
        const float d = (float)height;
        const float right = left + (float)width;
        const float bottom = top + (float)height;

        Gdiplus::GraphicsPath path;
        path.AddArc(left, top, d, d, 180.0f, 90.0f);
        path.AddArc(right - d, top, d, d, 270.0f, 90.0f);
        path.AddArc(right - d, bottom - d, d, d, 0.0f, 90.0f);
        path.AddArc(left, bottom - d, d, d, 90.0f, 90.0f);
        path.CloseFigure();

        // 胶囊本身半透明：能透出下面的画面，但不影响文字可读性
        Gdiplus::SolidBrush fill(Gdiplus::Color(200, 26, 28, 36));
        g.FillPath(&fill, &path);
        Gdiplus::Pen edge(Gdiplus::Color(120, 96, 100, 118), 1.0f);
        g.DrawPath(&edge, &path);

        Gdiplus::StringFormat fmt;
        fmt.SetAlignment(Gdiplus::StringAlignmentCenter);
        fmt.SetLineAlignment(Gdiplus::StringAlignmentCenter);
        fmt.SetFormatFlags(Gdiplus::StringFormatFlagsNoWrap);
        fmt.SetTrimming(Gdiplus::StringTrimmingEllipsisCharacter);
        Gdiplus::SolidBrush textBrush(Gdiplus::Color(255, 240, 242, 248));
        Gdiplus::RectF box(left + (float)padX, top, (float)(width - padX * 2), (float)height);
        g.DrawString(g_toast.text.c_str(), -1, &textFont, box, &fmt, &textBrush);
    }

    POINT origin = { 0, 0 };
    ClientToScreen(g_owner, &origin);
    const int x = (vw - width) / 2 - kMargin;
    const int y = vh - height - (vh / 6) + slide - kMargin;   // 居中偏下，离底 1/6

    PushLayerAlpha(g_toastWnd, memDc, bitmap, surfW, surfH, origin.x + x, origin.y + y, alpha);
    ShowWindow(g_toastWnd, SW_SHOWNOACTIVATE);

    SelectObject(memDc, oldBitmap);
    DeleteObject(bitmap);
    DeleteDC(memDc);
}

// 每帧由 HudDraw 推进：淡入 160ms、到期前 420ms 淡出、淡入时从下方 12px 滑上来
void UpdateToastAnim()
{
    if (g_toast.text.empty() || !g_toastWnd)
    {
        return;
    }

    const unsigned long long now = GetTickCount64();
    if (now >= g_toast.untilTick)
    {
        g_toast.text.clear();
        g_toast.lastAlpha = -1;
        g_toast.lastSlide = -1;
        if (g_toastWnd)
        {
            KillTimer(g_toastWnd, kHudToastTimerId);
        }
        ShowWindow(g_toastWnd, SW_HIDE);
        return;
    }

    constexpr unsigned long long fadeInMs = 160;
    constexpr unsigned long long fadeOutMs = 420;

    int alpha = 255;
    const unsigned long long elapsed = now - g_toast.startTick;
    if (elapsed < fadeInMs)
    {
        alpha = (int)(255ull * elapsed / fadeInMs);
    }

    const unsigned long long left = g_toast.untilTick - now;
    if (left < fadeOutMs)
    {
        const int fade = (int)(255ull * left / fadeOutMs);
        if (fade < alpha) { alpha = fade; }
    }

    if (alpha < 0) { alpha = 0; }
    if (alpha > 255) { alpha = 255; }

    const int slide = (12 * (255 - alpha)) / 255;

    if (alpha != g_toast.lastAlpha || slide != g_toast.lastSlide)
    {
        g_toast.lastAlpha = alpha;
        g_toast.lastSlide = slide;
        RenderToastHud(alpha, slide);
    }
}

}  // namespace

extern "C" __declspec(dllexport) void HudSetToast(const wchar_t* text, int durationMs)
{
    if (!text || !text[0])
    {
        g_toast.text.clear();
        if (g_toastWnd)
        {
            KillTimer(g_toastWnd, kHudToastTimerId);
            ShowWindow(g_toastWnd, SW_HIDE);
        }
        return;
    }

    if (!g_toastWnd && g_owner)
    {
        g_toastWnd = CreateLayerWindow(false);
    }
    if (!g_toastWnd)
    {
        HudLog("HudSetToast: no layer window (owner=%p)", g_owner);
        return;
    }

    g_toast.text = text;
    g_toast.startTick = GetTickCount64();
    g_toast.untilTick = g_toast.startTick + (durationMs > 0 ? (unsigned long long)durationMs : 3000ull);
    g_toast.lastAlpha = -1;
    g_toast.lastSlide = -1;

    SetTimer(g_toastWnd, kHudToastTimerId, kHudToastTimerMs, nullptr);
    UpdateToastAnim();   // 立刻画一帧，避免等下一帧视频

    HudLog("HudSetToast ok len=%u owner=%p wnd=%p", (unsigned)g_toast.text.size(), g_owner, g_toastWnd);
}

extern "C" __declspec(dllexport) int HudInit(void* d3dDevice)
{
    (void)d3dDevice;

    if (!g_font)
    {
        g_font = CreateFontW(-19, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                             DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                             CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
        g_iconFont = CreateFontW(-18, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                                 DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                                 CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe MDL2 Assets");
        HudLog("HudInit(GDI) font=%d icon=%d", g_font ? 1 : 0, g_iconFont ? 1 : 0);
    }

    return (g_font && g_iconFont) ? 0 : -1;
}

extern "C" __declspec(dllexport) void HudSetOwner(void* videoHwnd)
{
    // HUD 必须挂在顶层窗口上：挂在子窗口上的 owned popup 不会显示在视频之上
    g_owner = videoHwnd ? GetAncestor((HWND)videoHwnd, GA_ROOT) : nullptr;
    if (!g_owner)
    {
        return;
    }

    // 退出串流再进来时视频窗口是重建的：旧的层窗口挂在已销毁的 owner 上，
    // 必须拆掉重建，否则性能栏永远不出现。
    if (g_textWnd) { DestroyWindow(g_textWnd); g_textWnd = nullptr; }
    if (g_gearWnd) { DestroyWindow(g_gearWnd); g_gearWnd = nullptr; }
    if (g_toastWnd) { DestroyWindow(g_toastWnd); g_toastWnd = nullptr; }

    g_lastHudW = 0;
    g_lastHudH = 0;
    g_lastText.clear();
    g_lastX = g_lastY = -99999;
    g_lastOpacity = -1.0f;
    g_lastOriginX = g_lastOriginY = -99999;

    g_textWnd = CreateLayerWindow(false);
    g_toastWnd = CreateLayerWindow(false);
    g_toast.text.clear();
    g_toast.lastAlpha = -1;

    HudLog("HudSetOwner owner=%p text=%p gear=%p toast=%p", g_owner, g_textWnd, g_gearWnd, g_toastWnd);
}

extern "C" __declspec(dllexport) void HudSetAlign(int align)
{
    g_hud.align = align;
}

extern "C" __declspec(dllexport) void HudSetText(const wchar_t* text, float opacity, float x, float y)
{
    // 性能信息直接画在视频画面上（不再用独立的置顶窗口）
    g_hud.text = text ? text : L"";
    g_hud.opacity = opacity;
    g_hud.x = (int)x;
    g_hud.y = (int)y;
}

// 齿轮模块已停用：保留导出仅为兼容旧调用，内部一切置为不可见
extern "C" __declspec(dllexport) void HudSetGear(int x, int y, int visible)
{
    g_hud.gearX = x;
    g_hud.gearY = y;
    (void)x; (void)y; (void)visible;
    g_hud.gearVisible = 0;
}

extern "C" __declspec(dllexport) void HudSetGearVisible(int visible)
{
    (void)visible;
    g_hud.gearVisible = 0;
    if (g_gearWnd)
    {
        ShowWindow(g_gearWnd, SW_HIDE);
    }
}

extern "C" __declspec(dllexport) void HudGetGear(int* x, int* y)
{
    if (x) { *x = g_hud.gearX; }
    if (y) { *y = g_hud.gearY; }
}

extern "C" __declspec(dllexport) int HudTakeGearClick(void)
{
    return InterlockedExchange(&g_gearClicked, 0) != 0 ? 1 : 0;
}

extern "C" __declspec(dllexport) int HudHitGear(int x, int y)
{
    if (!g_hud.gearVisible)
    {
        return 0;
    }

    const int size = 40;
    if (x >= g_hud.gearX && x < g_hud.gearX + size &&
        y >= g_hud.gearY && y < g_hud.gearY + size)
    {
        return 1;   // 只是命中测试，不产生点击（点击由 WM_LBUTTONUP 直接置位 g_gearClicked）
    }

    return 0;
}

// 只是窗口移动：直接把分层窗口挪过去，不重绘内容
void MoveTextHud()
{
    if (!g_textWnd || !g_owner || g_lastHudW <= 0 || g_lastHudH <= 0)
    {
        return;
    }

    int drawX = g_hud.x;
    if (g_hud.align != 0)
    {
        RECT rc = {};
        GetClientRect(g_owner, &rc);
        const int avail = rc.right - rc.left;
        drawX = (g_hud.align == 1) ? (avail - g_lastHudW) / 2 : (avail - g_lastHudW - 16);
        if (drawX < 0) { drawX = 0; }
    }

    POINT origin = { 0, 0 };
    ClientToScreen(g_owner, &origin);
    SetWindowPos(g_textWnd, nullptr, origin.x + drawX, origin.y + g_hud.y, 0, 0,
                 SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
}

extern "C" __declspec(dllexport) void HudMoveNow(void)
{
    MoveTextHud();
}

extern "C" __declspec(dllexport) void HudSetVisible(int visible)
{
    g_hudVisible = visible != 0;
    if (!visible)
    {
        if (g_textWnd) { ShowWindow(g_textWnd, SW_HIDE); }
        if (g_gearWnd) { ShowWindow(g_gearWnd, SW_HIDE); }
        g_lastText.clear();
        return;
    }

    g_lastText.clear();
    RenderTextHud();
    RenderGearHud();
}

extern "C" __declspec(dllexport) void HudDraw(void* swapChain, int width, int height)
{
    (void)swapChain;

    // toast 和性能栏开关无关：每帧推进淡入淡出/上滑
    UpdateToastAnim();

    if (!g_owner || !g_hudVisible || (!g_textWnd && !g_gearWnd))
    {
        return;
    }

    // 串流窗口移动/缩放时也要重画：只比较相对坐标的话，卡片会滞后在旧位置
    POINT curOrigin = { 0, 0 };
    if (g_owner) { ClientToScreen(g_owner, &curOrigin); }
    const bool moved = curOrigin.x != g_lastOriginX || curOrigin.y != g_lastOriginY;

    const bool textChanged = g_hud.text != g_lastText || g_hud.x != g_lastX || g_hud.y != g_lastY ||
                             g_hud.opacity != g_lastOpacity;
    if (textChanged)
    {
        g_lastText = g_hud.text;
        g_lastX = g_hud.x;
        g_lastY = g_hud.y;
        g_lastOpacity = g_hud.opacity;
        g_lastOriginX = curOrigin.x;
        g_lastOriginY = curOrigin.y;
        RenderTextHud();
    }
    else if (moved)
    {
        g_lastOriginX = curOrigin.x;
        g_lastOriginY = curOrigin.y;
        MoveTextHud();
    }

    const bool gearChanged = g_hud.gearVisible != g_lastGearVisible ||
                             g_hud.gearX != g_lastGearX || g_hud.gearY != g_lastGearY;
    if (gearChanged)
    {
        g_lastGearVisible = g_hud.gearVisible;
        g_lastGearX = g_hud.gearX;
        g_lastGearY = g_hud.gearY;
        RenderGearHud();
    }
}
