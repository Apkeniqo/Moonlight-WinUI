using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MoonlightWinUI;

/// <summary>
/// 独立串流窗口：D3D11 视频面、键鼠/指针锁定、状态栏都在这里。
/// 由 <see cref="MainWindow"/> 在「演示流 / 连接桌面」时创建；关窗即收流（MS_Stop + ML_Close）。
/// </summary>
public sealed partial class StreamWindow : Window
{
    private readonly string _host;
    private readonly bool _demo;
    private readonly StreamSettings _settings;
    private readonly int _appId;

    // 绝对鼠标的虚拟光标（流画面像素坐标）
    private double _absX;
    private double _absY;
    private int _fittedStreamW;
    private int _fittedStreamH;
    private int _absW;
    private int _absH;
    private bool _absReady;
    private int _absLogCount;
    private NativeMouse.POINT _lastCursorPhys;
    private readonly string? _appTitle;
    private VideoSurface? _video;

    /// <summary>当前连接的主机（主窗口「重新配对/重连」时要用）。</summary>
    public string Host => _host;

    public bool IsDemo => _demo;

    public int AppId => _appId;

    public string? AppTitle => _appTitle;

    public bool QuitAfterStream => _settings.QuitAfterStream;

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private int _videoFrames;
    private double _lastVideoReport = -1;
    private bool _isActive = true;

    public StreamWindow(string host, bool demo, StreamSettings settings, int appId = 1, string? appTitle = null)
    {
        InitializeComponent();

        ChildDiag($"ctor: useChildVideo={_useChildVideo}");

        _host = host;
        _demo = demo;
        _settings = settings.Clone();
        StreamSettings.Saved += OnSettingsSaved;
        _appId = appId;
        _appTitle = appTitle;

        // 和主界面同一套窗口材质 + 自绘标题栏（内容延伸到标题栏，材质才铺得满）
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // 窗口图标：AppWindow 的图标（任务栏/Alt-Tab）+ 标题栏 Image 都要设，
        // 否则串流窗口会显示 Windows 默认图标
        try
        {
            var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
            var icoExists = System.IO.File.Exists(icoPath);
            if (icoExists)
            {
                AppWindow.SetIcon(icoPath);
            }
            ChildDiag($"SetIcon: exists={icoExists} path={icoPath}");
        }
        catch (Exception ex)
        {
            ChildDiag($"SetIcon failed: {ex.Message}");
        }

        try
        {
            var pngPath = System.IO.Path.Combine(AppContext.BaseDirectory, "app.png");
            var pngExists = System.IO.File.Exists(pngPath);
            if (pngExists)
            {
                TitleIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(pngPath));
            }
            ChildDiag($"TitleIcon: exists={pngExists} srcNull={TitleIcon.Source is null} path={pngPath}");
        }
        catch (Exception ex)
        {
            ChildDiag($"TitleIcon failed: {ex.Message}");
        }

        UpdateTitle();

        RootGrid.Loaded += (_, _) =>
        {
            ApplyWindowMode();
            FitVideoSurface();
            PositionOverlayButton();

            // 拦 Win 键（XAML 收不到它）
            _streamHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            var subOk = WindowSubclass.InstallForAllChildren(_streamHwnd, OnStreamSetCursor) > 0;
            ChildDiag($"subclass install hwnd={_streamHwnd} ok={subOk}");
            NativeMouse.CursorOwnerWindow = _streamHwnd;
            AppWindow.Changed += (_, args) =>
            {
                if (args.DidPositionChange || args.DidSizeChange)
                {
                    DispatcherQueue.TryEnqueue(UpdateChildVideoRect);
                }
            };

            NativeKeyboardHook.ShouldSwallowKey = OnStreamKeyHook;
            NativeKeyboardHook.Install();

            // 测试钩子：ML_SHOWCONTROL=1 时自动展开控制浮层（方便截图/验证布局）
            if (Environment.GetEnvironmentVariable("ML_SHOWCONTROL") == "1")
            {
                ApplyDock(peek: false);
                ToggleControlPanel();
            }
        };
        // 试验：用反射设置 ProtectedCursor（Q&A 里说的客户端区域方案）
        // 诊断日志统一走 DiagLog（%LOCALAPPDATA%\MoonlightForPC → TEMP → 程序目录），
        // 不能直接写 AppContext.BaseDirectory：安装版在 Program Files，普通权限写不进去，
        // 之前这里会抛 UnauthorizedAccessException（catch 里又写一次 → 从构造函数逃出去，
        // 表现为"打开串流窗口失败：Access to the path ... is denied"）。
        try
        {
            var prop = typeof(Microsoft.UI.Xaml.UIElement).GetProperty(
                "ProtectedCursor",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (prop is not null)
            {
                var cursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.IBeam);
                prop.SetValue(RootGrid, cursor);
                DiagLog.Write("cursor-diag.log", $"ProtectedCursor set via reflection: {prop.Name}");
            }
            else
            {
                DiagLog.Write("cursor-diag.log", "ProtectedCursor property not found");
            }
        }
        catch (Exception ex)
        {
            // 只记日志，绝不能再让异常从构造函数逃出去（会挡住整个串流窗口）
            DiagLog.Write("cursor-diag.log", $"ProtectedCursor failed: {ex.GetType().Name} {ex.Message}");
        }
        InitOverlayBehavior();
        OverlayCanvas.SizeChanged += (_, _) => PositionOverlayButton();

        // 设置里的「显示性能信息」：控制顶部浮窗
        PerfOverlay.Visibility = _settings.ShowPerformanceOverlay ? Visibility.Visible : Visibility.Collapsed;
        ApplyPerfOverlayStyle();
        if (_settings.ShowPerformanceOverlay)
        {
            _perfTimer.Interval = TimeSpan.FromMilliseconds(500);
            _perfTimer.Tick += PerfTimer_Tick;
            _perfTimer.Start();
        }

        // 设置里的「保持屏幕常亮」
        if (_settings.KeepAwake)
        {
            SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
        }

        VideoArea.SizeChanged += (_, _) => FitVideoSurface();
        VideoPanel.SizeChanged += OnVideoPanelSizeChanged;
        CompositionTarget.Rendering += OnRendering;

        // 渲染兜底：Win32 串流模式下这个 WinUI 窗口是隐藏的（AppWindow.Hide），
        // 一旦 XAML 合成器停摆（窗口被遮挡/最小化/系统降频），CompositionTarget.Rendering
        // 就不再送帧，原生视频窗口会停在最后一帧 —— 表现就是"画面卡住"，而应用本身还活着。
        // 这里用定时器看着：Rendering 超过 40ms 没来就自己驱动一帧。
        //
        // 间隔必须远小于目标帧时间：隐藏窗口下 Rendering 本来就不来，这里就是**主驱动**。
        // 原来 15ms ≈ 66fps 上限，100fps 串流会被压到 60 多的观感 —— 改成 8ms（≈125fps）。
        _renderWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
        _renderWatchdog.Tick += (_, _) =>
        {
            if (_video is null)
            {
                return;
            }
            if (Environment.TickCount64 - _lastCompositionTickMs < 40)
            {
                return;   // Rendering 正常，不插手
            }
            RenderTick();
        };
        _renderWatchdog.Start();

        StartClipboardSync();

        // 渲染泵心跳：UI 线程要是 3 秒没跑过 RenderTick（被原生调用阻塞之类），
        // 从后台线程记一行日志，用来区分"解码卡住"和"UI 线程被卡住"。
        _lastRenderTickMs = Environment.TickCount64;
        StartRenderHeartbeat();
        StartConnectionWatch();   // ���依赖「显示性能信息」开关，独立启动


        // 切走窗口就解锁：不然指针一直藏着，用户会以为鼠标坏了
        Activated += (_, e) =>
        {
            _isActive = e.WindowActivationState != WindowActivationState.Deactivated;
            if (!_isActive)
            {
                ExitPointerLock("window deactivated");
                return;
            }

            // 回到窗口（比如关掉开始菜单/别的窗口）：绝对模式先把主机光标对到本地指针上
            if (_settings.AbsoluteMouse)
            {
                DispatcherQueue.TryEnqueue(SyncAbsoluteToSystemCursor);
            }
        };

        // 本地复制文件 → 通知主机（客户端→主机方向的原生剪贴板文件传输）
        try
        {
            Clipboard.ContentChanged += OnClipboardContentChanged;
        }
        catch
        {
        }

        // 关窗先解锁（恢复系统指针），再 MS_Stop / ML_Close，别把主机会话挂着
        Closed += (_, _) =>
        {
            _closed = true;
            try
            {
                Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged -= OnClipboardContentChanged;
            }
            catch
            {
            }
            ExitPointerLock("window closed");
            _perfTimer.Stop();
            _perfTimer.Tick -= PerfTimer_Tick;
            WindowSubclass.Uninstall();
            NativeKeyboardHook.ShouldSwallowKey = null;
            NativeKeyboardHook.Uninstall();
            _video?.SendKey(NativeKeyboardHook.VkLeftWin, false);
            _video?.SendKey(NativeKeyboardHook.VkRightWin, false);
            _cursorTimer.Stop();
            // 性能卡片定时器（500ms）以前没停：关窗后 _video 被 Dispose 并置 null，
            // 它的下一拍就 _video.GetPerf() → NullReferenceException → 闪退。
            // "退出串流 / 退出并结束串流"必现就是这个原因。
            _perfCardTimer?.Stop();
            _connectTimeoutTimer?.Stop();
            _stageTimer?.Stop();
            _peekTimer.Stop();
            StreamSettings.Saved -= OnSettingsSaved;
            _renderWatchdog?.Stop();
            _clipboardTimer?.Stop();
            _connWatch?.Stop();
            _pointerTimer?.Stop();
            NativeMouse.RestoreSystemCursor();
            _gamepad?.Dispose();
            _gamepad = null;
            _video?.Dispose();
            _video = null;
            SetThreadExecutionState(EsContinuous);   // 解除防休眠

            // 控制面板是隐藏窗口（SafeClose 里 AppWindow.Hide），不显式关掉的话
            // WinUI 认为还有活窗口 —— 关主窗口后进程会赖在后台，只能去任务管理器结束。
            try { _controlWindow?.Close(); } catch { }
            _controlWindow = null;
        };
    }

    // ---- 性能浮窗：每 0.5s 取一次 native 的 6 个指标 ----
    // ---- 悬浮按钮：贴边停靠，不用时半隐藏 ----
    private bool _draggingButton;
    private bool _buttonMoved;
    private Windows.Foundation.Point _dragStartPoint;
    private double _dragStartLeft;
    private double _dragStartTop;
    private string _dockSide = "right";
    private double _dockFraction = 0.08;
    private bool _peeked = true;
    private readonly DispatcherTimer _peekTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };

    private const double DockMargin = 6;
    private const double PeekVisible = 12;

    private void InitOverlayBehavior()
    {
        _peekTimer.Tick += (_, _) =>
        {
            _peekTimer.Stop();
            if (!_draggingButton && ControlPanel.Visibility != Visibility.Visible)
            {
                ApplyDock(peek: true);
            }
        };

        ControlButton.PointerEntered += (_, _) =>
        {
            _peekTimer.Stop();
            ApplyDock(peek: false);
        };

        ControlButton.PointerExited += (_, _) =>
        {
            if (!_draggingButton && ControlPanel.Visibility != Visibility.Visible)
            {
                _peekTimer.Start();
            }
        };

        ControlPanel.SizeChanged += (_, _) =>
        {
            if (ControlPanel.Visibility == Visibility.Visible)
            {
                PositionControlPanel();
            }
        };
    }

    private void SchedulePeek()
    {
        if (!_draggingButton && ControlPanel.Visibility != Visibility.Visible)
        {
            _peekTimer.Start();
        }
    }

    private void PositionOverlayButton()
    {
        if (OverlayCanvas.ActualWidth < 2 || OverlayCanvas.ActualHeight < 2)
        {
            return;
        }

        ApplyDock(_peeked);
    }

    /// <summary>把按钮摆到当前停靠边上；peek = true 时只露出一小条。</summary>
    private void ApplyDock(bool peek)
    {
        var canvasW = OverlayCanvas.ActualWidth;
        var canvasH = OverlayCanvas.ActualHeight;
        if (canvasW < 2 || canvasH < 2)
        {
            return;
        }

        var w = ControlButton.Width;
        var h = ControlButton.Height;
        _peeked = peek;
        _dockFraction = Math.Clamp(_dockFraction, 0, 1);

        double left;
        double top;
        switch (_dockSide)
        {
            case "left":
                left = peek ? PeekVisible - w : DockMargin;
                top = DockMargin + _dockFraction * Math.Max(0, canvasH - h - DockMargin * 2);
                break;
            case "top":
                top = peek ? PeekVisible - h : DockMargin;
                left = DockMargin + _dockFraction * Math.Max(0, canvasW - w - DockMargin * 2);
                break;
            case "bottom":
                top = peek ? canvasH - PeekVisible : canvasH - h - DockMargin;
                left = DockMargin + _dockFraction * Math.Max(0, canvasW - w - DockMargin * 2);
                break;
            default:
                left = peek ? canvasW - PeekVisible : canvasW - w - DockMargin;
                top = DockMargin + _dockFraction * Math.Max(0, canvasH - h - DockMargin * 2);
                break;
        }

        Canvas.SetLeft(ControlButton, left);
        Canvas.SetTop(ControlButton, top);

        if (ControlPanel.Visibility == Visibility.Visible)
        {
            PositionControlPanel();
        }
    }

    /// <summary>松手后吸附到最近的一条边，并记住沿边位置。</summary>
    private void SnapToNearestEdge()
    {
        var canvasW = OverlayCanvas.ActualWidth;
        var canvasH = OverlayCanvas.ActualHeight;
        var w = ControlButton.Width;
        var h = ControlButton.Height;
        var left = Canvas.GetLeft(ControlButton);
        var top = Canvas.GetTop(ControlButton);
        if (double.IsNaN(left)) { left = 0; }
        if (double.IsNaN(top)) { top = 0; }

        var dLeft = left;
        var dRight = canvasW - w - left;
        var dTop = top;
        var dBottom = canvasH - h - top;

        var min = Math.Min(Math.Min(dLeft, dRight), Math.Min(dTop, dBottom));
        if (min == dLeft)
        {
            _dockSide = "left";
            _dockFraction = FractionOf(top, canvasH - h);
        }
        else if (min == dRight)
        {
            _dockSide = "right";
            _dockFraction = FractionOf(top, canvasH - h);
        }
        else if (min == dTop)
        {
            _dockSide = "top";
            _dockFraction = FractionOf(left, canvasW - w);
        }
        else
        {
            _dockSide = "bottom";
            _dockFraction = FractionOf(left, canvasW - w);
        }

        ApplyDock(peek: false);
        SchedulePeek();
    }

    private static double FractionOf(double value, double range)
        => range <= 1 ? 0 : Math.Clamp(value / range, 0, 1);

    private void ControlButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // 只认「左键按住」拖动：鼠标不是左键按下、或者触摸/笔，都不开始拖
        var point = e.GetCurrentPoint(OverlayCanvas);
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
            !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _peekTimer.Stop();
        ApplyDock(peek: false);

        _draggingButton = true;
        _buttonMoved = false;
        _dragStartPoint = e.GetCurrentPoint(OverlayCanvas).Position;
        _dragStartLeft = Canvas.GetLeft(ControlButton);
        _dragStartTop = Canvas.GetTop(ControlButton);
        if (double.IsNaN(_dragStartLeft)) { _dragStartLeft = 0; }
        if (double.IsNaN(_dragStartTop)) { _dragStartTop = 0; }
        ControlButton.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void ControlButton_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingButton)
        {
            return;
        }

        var p = e.GetCurrentPoint(OverlayCanvas).Position;
        var dx = p.X - _dragStartPoint.X;
        var dy = p.Y - _dragStartPoint.Y;
        if (Math.Abs(dx) + Math.Abs(dy) > 4)
        {
            _buttonMoved = true;
        }

        var canvasW = OverlayCanvas.ActualWidth;
        var canvasH = OverlayCanvas.ActualHeight;
        var left = Math.Clamp(_dragStartLeft + dx, 0, Math.Max(0, canvasW - ControlButton.Width));
        var top = Math.Clamp(_dragStartTop + dy, 0, Math.Max(0, canvasH - ControlButton.Height));
        Canvas.SetLeft(ControlButton, left);
        Canvas.SetTop(ControlButton, top);

        if (ControlPanel.Visibility == Visibility.Visible)
        {
            PositionControlPanel();
        }

        e.Handled = true;
    }

    private void ControlButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        ControlButton.ReleasePointerCapture(e.Pointer);
        _draggingButton = false;

        if (_buttonMoved)
        {
            // 拖过 = 重新停靠到最近的边
            SnapToNearestEdge();
        }
        else
        {
            ToggleControlPanel();
        }

        e.Handled = true;
    }

    private void ControlButton_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _draggingButton = false;
    }

    private void PositionControlPanel()
    {
        var canvasW = OverlayCanvas.ActualWidth;
        var canvasH = OverlayCanvas.ActualHeight;
        if (canvasW < 2 || canvasH < 2)
        {
            return;
        }

        // 浮层宽度不能超出画面区，否则右半边会被裁掉
        ControlPanel.MaxWidth = Math.Max(200, canvasW - 24);

        var panelW = ControlPanel.ActualWidth > 0
            ? ControlPanel.ActualWidth
            : Math.Min(ControlPanel.Width, ControlPanel.MaxWidth);
        var panelH = ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 320;

        var buttonLeft = Canvas.GetLeft(ControlButton);
        var buttonTop = Canvas.GetTop(ControlButton);
        if (double.IsNaN(buttonLeft)) { buttonLeft = canvasW - ControlButton.Width - DockMargin; }
        if (double.IsNaN(buttonTop)) { buttonTop = DockMargin; }

        double left;
        double top;

        if (_dockSide == "left")
        {
            left = buttonLeft + ControlButton.Width + 8;
            top = buttonTop;
        }
        else
        {
            left = buttonLeft + ControlButton.Width - panelW;
            top = buttonTop + ControlButton.Height + 8;
        }

        if (left + panelW > canvasW)
        {
            left = canvasW - panelW;
        }

        if (top + panelH > canvasH)
        {
            top = buttonTop - panelH - 8;
        }

        Canvas.SetLeft(ControlPanel, Math.Clamp(left, 0, Math.Max(0, canvasW - panelW)));
        Canvas.SetTop(ControlPanel, Math.Clamp(top, 0, Math.Max(0, canvasH - panelH)));
    }
    /// <summary>悬浮按钮：切换传输控制浮层（拖动过就不算点击）。</summary>
    private ControlWindow? _controlWindow;
    // ---- 断线自动重连 ----
    private DispatcherTimer? _connWatch;
    private DispatcherTimer? _idrTimer;     // 重连恢复后催 IDR（主机可能迟迟不发关键帧 → 绿/黑屏）
    private int _idrRetryLeft;
    private int _reconnectAttempts;
    private bool _reconnecting;
    private bool _wasConnected;
    private long _reconnectGraceUntil;   // StartStream 返回后的宽限期（native 建连要几秒，别被看门狗连环掐断）
    private long _lastPackets = -1;       // 上一次看到的接收包数
    private long _lastPacketsTick;        // 包数最后一次变化的时刻
    private long _reconnectStartTick;     // 本轮重连开始时刻（判断恢复要看这之后有没有新包）
    private bool _packetsGrew;            // 本次采样包数是否真的增长（排除 StartStream 清零）
    private bool _gotPacketsThisSession;  // 本轮会话是否收到过视频包（首帧前不能判停滞，否则会无限重连）
    private long _sessionStartTick;       // 本轮 StartStream 成功时刻（首帧宽限从这算）
    private int _healthyTicks;            // 连续健康采样数（恢复要稳定 2 拍）
    private int _consecutiveFailures;     // 连续失败次数（只增不减，保证最终能放弃）
    private long _lastWatchDiagTick;      // 看门狗诊断日志节流
    private bool _overlayVisible;         // 遮罩当前是否显示（单一真相源）
    private long _firstFailTick;          // 本轮断线开始时刻（放弃判定改用时间预算）
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _overlayHideTimer;   // 「已重新连接」提示的隐藏定时器（可取消）
    private const int StallMs = 1500;     // 多久没有新包就判定断线（不等 MLC 的 TCP 超时）
    private bool _gaveUpReconnect;
    private const int MaxReconnectAttempts = 5;

    private DispatcherTimer? _panelFollowTimer;   // 面板打开期间跟随串流窗口移动
    private int _panelW, _panelH;                 // 面板打开时的尺寸（跟随重定位要复用）
    private (int L, int T, int W, int H) _panelAnchor;

    private void ToggleControlPanel()
    {
        if (_useChildVideo)
        {
            // Win32 弹窗模式：齿轮直接弹出原生菜单（分辨率/码率/全屏），不再开窗口
            ShowGearMenu();
            return;
        }

        if (ControlPanel.Visibility != Visibility.Visible)
        {
            SyncControlsFromSettings();
            _peekTimer.Stop();
            ApplyDock(peek: false);

            ControlPanel.Visibility = Visibility.Visible;
            PositionControlPanel();
            // 布局完成后再算一次，避免第一次打开时尺寸还是 0 导致位置偏掉
            DispatcherQueue.TryEnqueue(PositionControlPanel);
            return;
        }

        ControlPanel.Visibility = Visibility.Collapsed;
    }


    /// <summary>原生弹窗「应用」回调（由 native 以函数指针调用）。</summary>
    private void OnPanelApply(int width, int height, int kbps, int fullscreen)
    {
        ApplyStreamSettings(width, height, kbps, fullscreen != 0);
    }
    /// <summary>用 WinUI 的 ControlWindow 做串流页弹窗（Fluent 外观），中心对齐串流窗口。</summary>
    /// <summary>
    /// 面板跟随：面板现在只在"串流窗口失焦"时才收起，所以串流窗口移动/缩放时
    /// 必须让它跟着重新居中，否则会飘在原地。120ms 轮询窗口矩形，变化才动。
    /// </summary>
    private void StartPanelFollow()
    {
        _panelFollowTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };   // 只做兜底
        if (_panelFollowTimer.IsEnabled)
        {
            return;
        }

        _panelFollowTimer.Tick += PanelFollowTick;
        _panelFollowTimer.Start();
    }

    private void StopPanelFollow()
    {
        if (_panelFollowTimer is null)
        {
            return;
        }

        _panelFollowTimer.Stop();
        _panelFollowTimer.Tick -= PanelFollowTick;
    }

    private void PanelFollowTick(object? sender, object e) => RepositionPanelNow();   // 兜底（正常由 native 回调实时触发）

    /// <summary>按串流窗口当前矩形把面板重新居中；窗口没变就直接返回。</summary>
    private void RepositionPanelNow()
    {
        if (_closed || _controlWindow is null || _video is null)
        {
            StopPanelFollow();
            return;
        }

        try
        {
            if (!GetWindowRect(_video.StreamWindowHandle, out var r))
            {
                return;
            }

            var w = r.Right - r.Left;
            var h = r.Bottom - r.Top;
            if (w < 80 || h < 80)
            {
                return;   // 最小化/被收起时不动
            }

            if (r.Left == _panelAnchor.L && r.Top == _panelAnchor.T &&
                w == _panelAnchor.W && h == _panelAnchor.H)
            {
                return;   // 没动
            }

            _panelAnchor = (r.Left, r.Top, w, h);

            var menuW = Math.Min(_panelW, Math.Max(320, w - 40));
            var menuH = Math.Min(_panelH, Math.Max(240, h - 40));
            var x = r.Left + (w - menuW) / 2;
            var y = r.Top + (h - menuH) / 2;

            _controlWindow.Reposition(x, y, menuW, menuH);
        }
        catch
        {
            // 跟随失败无所谓，下一拍再试
        }
    }

    private void ShowFluentPanel()
    {
        var scale = VideoHost.XamlRoot?.RasterizationScale ?? 1.0;
        if (_video is not null && GetWindowRect(_video.StreamWindowHandle, out var rect))
        {
            var winW = rect.Right - rect.Left;
            var winH = rect.Bottom - rect.Top;
            var menuW = Math.Min((int)Math.Round(620 * scale), Math.Max(420, winW - 80));
            var menuH = Math.Min((int)Math.Round(420 * scale), Math.Max(320, winH - 80));
            var x = rect.Left + (winW - menuW) / 2;
            var y = rect.Top + (winH - menuH) / 2;

            EnsureControlWindow();

            _controlWindow.ShowAt(x, y, scale, menuW, menuH);

            _panelW = menuW;
            _panelH = menuH;
            _panelAnchor = (rect.Left, rect.Top, winW, winH);
            StartPanelFollow();   // 面板不再是"失焦即关"，串流窗口移动时它得跟着走
        }
    }
    /// <summary>
    /// 预创建控制面板。老机器上现场 new ControlWindow（建 WinUI 窗口）会阻塞 UI 线程
    /// 3~4 秒，表现就是"打开菜单画面卡住"；提前建好，打开时只剩 ShowAt。
    /// </summary>
    private void EnsureControlWindow()
    {
        if (_controlWindow is not null || _closed)
        {
            return;
        }

        var started = Environment.TickCount64;
        _controlWindow = new ControlWindow(_settings, ApplyStreamSettings, _host);
        _controlWindow.QuitStream = () => { try { Close(); } catch { } };
        _controlWindow.QuitStreamAndExit = () => { try { TryEndRemoteApp(); } catch { } try { Close(); } catch { } };
        _controlWindow.Closed += (_, _) =>
        {
            try { _video?.SetFollowWindow(IntPtr.Zero); } catch { }
            _controlWindow = null;
            StopPanelFollow();
        };

        ChildDiag($"EnsureControlWindow 耗时 {Environment.TickCount64 - started} ms");
    }

    private void ShowGearMenu()
    {
        // 纯 Win32 串流窗口：用 GDI 自绘的原生控制弹窗
        if (_useWin32Stream && _video is not null)
        {
            _panelApplyDelegate ??= new VideoSurface.PanelApplyDelegate(OnPanelApply);
            _video.SetPanelApplyCallback(_panelApplyDelegate);
            ShowFluentPanel();
            return;
        }
        // 弹窗始终在画面正中：算屏幕坐标（视频弹窗客户区原点 + 居中偏移）
        var scale = VideoHost.XamlRoot?.RasterizationScale ?? 1.0;
        var videoW = (int)Math.Round(VideoHost.ActualWidth * scale);
        var videoH = (int)Math.Round(VideoHost.ActualHeight * scale);

        var origin = default(NativeMouse.POINT);
        ClientToScreen(_streamHwnd, ref origin);

        // 以整个视频区域为基准居中（VideoArea 覆盖视频画面）
        var areaOrigin = VideoArea.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
        var areaW = (int)Math.Round(VideoArea.ActualWidth * scale);
        var areaH = (int)Math.Round(VideoArea.ActualHeight * scale);
        var menuW = (int)Math.Round(520 * scale);
        var menuH = (int)Math.Round(360 * scale);
        var x = (int)Math.Round(origin.X + areaOrigin.X * scale + (areaW - menuW) / 2.0);
        var y = (int)Math.Round(origin.Y + areaOrigin.Y * scale + (areaH - menuH) / 2.0);

        EnsureControlWindow();

        _controlWindow.ShowAt(x, y, scale);
    }

    /// <summary>请求主机结束当前运行的应用（Sunshine /cancel），结束后关闭串流窗口。</summary>
    private bool TryEndRemoteApp() => HostApi.CancelRunningApp(_host, _settings.HostPort - 5);

    /// <summary>码率即时生效：走 Sunshine 基地版的 /bitrate（同一会话，不重连）。</summary>
    private bool TryChangeBitrateOnHost(int kbps)
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var ok = NativeTls.TryGet(
                _host, _settings.HostPort - 5,
                $"/bitrate?bitrate={kbps}&clientname={Uri.EscapeDataString(Environment.MachineName)}",
                CredStore.CrtPath,
                CredStore.KeyPath,
                out var body, out var error);

            StreamText.Text = ok ? $"码率已切换：{kbps / 1000.0:F0} Mbps" : $"改码率失败：{error}";
            return ok && body.Contains("status_code=\"200\"");
        }
        catch (Exception ex)
        {
            StreamText.Text = "改码率失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>分辨率：基地版要求走控制流协议，HTTP 会返回 400 → 返回 false 由调用方回退重连。</summary>
    private void ControlClose_Click(object sender, RoutedEventArgs e)
    {
        ControlPanel.Visibility = Visibility.Collapsed;
        if (_useChildVideo)
        {
            _video?.ShowChildVideo(true);
            _video?.SetHudVisible(_settings.ShowPerformanceOverlay);
        }
        SchedulePeek();
    }

    private void UpdateFullScreenButton()
    {
        if (ControlFullScreenButton is not null)
        {
            ControlFullScreenButton.Content = _settings.FullScreen ? "窗口化" : "全屏";
        }
    }

    /// <summary>全屏/窗口切换按钮：点一下立刻切，不等「应用」。</summary>
    private void ControlFullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.FullScreen = !_settings.FullScreen;
        _settings.Save();
        ApplyWindowMode();
        UpdateFullScreenButton();

        // 全屏切换后窗口尺寸变了，重新摆一下控制浮层
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ControlPanel.Visibility == Visibility.Visible)
            {
                PositionControlPanel();
            }
        });
    }
    private void ControlBitrate_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (ControlBitrateText is not null)
        {
            ControlBitrateText.Text = $"{e.NewValue:F0} Mbps";
        }
    }
    private void SyncControlsFromSettings()
    {
        if (ControlResolution.Items.Count == 0)
        {
            foreach (var r in StreamSettings.Resolutions)
            {
                ControlResolution.Items.Add(new ComboBoxItem { Content = $"{r.Width} × {r.Height}", Tag = r });
            }
        }

        var current = Array.FindIndex(StreamSettings.Resolutions, r => r.Width == _settings.Width && r.Height == _settings.Height);
        ControlResolution.SelectedIndex = current >= 0 ? current : 2;
        // 上限和设置页一致（1000 Mbps）：以前是 100，HUD 一应用参数就会把码率截成 100 写回设置
        ControlBitrate.Value = Math.Clamp(_settings.BitrateKbps / 1000.0, 5, 1000);
        ControlBitrateText.Text = $"{ControlBitrate.Value:F0} Mbps";
        UpdateFullScreenButton();
        ControlStatusText.Text = string.Empty;
    }
    private async void ControlApply_Click(object sender, RoutedEventArgs e)
    {
        var wantWidth = _settings.Width;
        var wantHeight = _settings.Height;
        if (ControlResolution.SelectedItem is ComboBoxItem item && item.Tag is ValueTuple<int, int> res)
        {
            wantWidth = res.Item1;
            wantHeight = res.Item2;
        }

        var wantBitrate = (int)Math.Round(ControlBitrate.Value) * 1000;
        ControlStatusText.Text = string.Empty;
        ApplyStreamSettings(wantWidth, wantHeight, wantBitrate, _settings.FullScreen);

        await System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>应用分辨率/码率/全屏（控制面板和独立控制窗口共用）。</summary>
    internal void ApplyStreamSettings(int wantWidth, int wantHeight, int wantBitrate, bool wantFullScreen)
    {

        // 兜底：0/负 的分辨率一律按「本机分辨率」处理，绝不能让 0x0 流进设置和请求
        if (wantWidth <= 0 || wantHeight <= 0)
        {
            var (nativeWidth, nativeHeight) = ScreenInfo.PrimaryPixels();
            wantWidth = wantWidth > 0 ? wantWidth : nativeWidth;
            wantHeight = wantHeight > 0 ? wantHeight : nativeHeight;
            ChildDiag($"resolution: 收到非法值，按本机 {wantWidth}x{wantHeight} 处理");
        }

        // 注意：调用方（设置页）通常先把 _settings 改成新值再调这里，
        // 所以不能用 _settings 做比较（永远相等 → 永远不生效）。
        // 分辨率用 native 的实际流尺寸比较；码率没有可靠当前值，直接应用（同值无害）。
        _video?.RefreshStreamSize();
        var curW = _video?.StreamWidth ?? 0;
        var curH = _video?.StreamHeight ?? 0;
        var resolutionChanged = _video is null || wantWidth != curW || wantHeight != curH;
        ChildDiag($"resolution: apply want={wantWidth}x{wantHeight} actual={curW}x{curH} changed={resolutionChanged}");
        var bitrateChanged = wantBitrate != _settings.BitrateKbps;
        var fullScreenChanged = wantFullScreen != _settings.FullScreen;

        if (fullScreenChanged)
        {
            _settings.FullScreen = wantFullScreen;
            _settings.Save();
            ApplyWindowMode();
        }

        // 1) 码率：即时生效，不重连
        if (bitrateChanged)
        {
            _settings.BitrateKbps = wantBitrate;
            _settings.Save();
            TryChangeBitrateOnHost(wantBitrate);
        }

        // 2) 分辨率：先试基地版的 HTTP 接口；不支持就走重连（控制流协议我们还没接）
        if (resolutionChanged)
        {
            _settings.Width = wantWidth;
            _settings.Height = wantHeight;
            _settings.Save();

            // PyroWave 帧不带宽高：先按目标尺寸重建解码器，再走控制流热切换（比重连快）
            if (_video is not null && _video.GetVideoInfo().Codec == 4)
            {
                var pyroRc = _video.RequestResolution(wantWidth, wantHeight);
                if (pyroRc == 0)
                {
                    _video.SetPyrowaveTargetSize(wantWidth, wantHeight);
                    UpdateTitle();
                    _video.SetVideoAspect(wantWidth, wantHeight);
                    ChildDiag($"resolution: pyrowave control-stream ok {wantWidth}x{wantHeight}");
                        _resolutionSwitchUntil = Environment.TickCount64 + 12000;   // 切分辨率期间暂停 stall 判定
                    _ = VerifyResolutionAppliedAsync(wantWidth, wantHeight);
                }
                else
                {
                    ChildDiag($"resolution: pyrowave control-stream rc={pyroRc}, fallback restart");
                    _ = RestartStreamAsync();
                }
                return;
            }

            // 优先走 Sunshine 控制流协议（0x5507）：主机支持时即时生效、不重连
            var resRc = _video is null ? -1 : _video.RequestResolution(wantWidth, wantHeight);
            if (resRc == 0)
            {
                UpdateTitle();
                _video?.SetVideoAspect(wantWidth, wantHeight);
                ChildDiag($"resolution: control-stream ok {wantWidth}x{wantHeight}");
            _resolutionSwitchUntil = Environment.TickCount64 + 12000;   // 切分辨率期间暂停 stall 判定
                _ = VerifyResolutionAppliedAsync(wantWidth, wantHeight);
            }
            else
            {
                // 老版本主机不支持 → 回退重连
                UpdateTitle();
                ChildDiag($"resolution: control-stream rc={resRc}, fallback restart");
                _ = RestartStreamAsync();
            }
        }
        else if (!bitrateChanged && !fullScreenChanged)
        {
            ControlStatusText.Text = "设置已保存";
        }
    }

    private int _resolutionVerifySeq;

    // 分辨率热切换窗口：主机 teardown/重协商期间会短暂停流，
    // 不能把它当成断线（否则会触发重连 → StopStream 与 native 撞车 → 卡死/闪退）
    private long _resolutionSwitchUntil;

    /// <summary>
    /// 控制流请求返回 0 只代表包发出去了，不代表主机真的切了分辨率。
    /// 最多等 5 秒看新尺寸首帧；没等到就记日志 + 在控制面板提示，避免“改了没生效”无从判断。
    /// </summary>
    private async System.Threading.Tasks.Task VerifyResolutionAppliedAsync(int wantWidth, int wantHeight)
    {
        var seq = ++_resolutionVerifySeq;
        for (var i = 0; i < 50; i++)
        {
            await System.Threading.Tasks.Task.Delay(100);
            if (seq != _resolutionVerifySeq)
            {
                return;   // 有更新的请求，这里的结果已过时
            }

            _video?.RefreshStreamSize();
            var video = _video;
            if (video is null)
            {
                return;
            }

            if (video.StreamWidth == wantWidth && video.StreamHeight == wantHeight)
            {
                ChildDiag($"resolution: applied {wantWidth}x{wantHeight} after {(i + 1) * 100}ms");
                return;
            }
        }

        if (seq != _resolutionVerifySeq)
        {
            return;
        }

        _video?.RefreshStreamSize();
        ChildDiag($"resolution: NOT applied want={wantWidth}x{wantHeight} actual={_video?.StreamWidth}x{_video?.StreamHeight} after 5s");
        ControlStatusText.Text = "主机没有切到该分辨率（显示器不支持或主机拒绝），可重试或改回原分辨率";
    }

    private bool _restarting;
    private bool _deviceLostReported;
    private bool _hdrFallbackTried;   // PyroWave + HDR 失败后只降级一次
    private string _lastStage = string.Empty;
    private long _stageStuckSince;    // 阶段开始停滞的时刻（TickCount64），0 = 没停滞

    private async System.Threading.Tasks.Task RestartStreamAsync()
    {
        if (_demo || _video is null)
        {
            return;
        }

        if (_restarting)
        {
            ChildDiag("restart: 已在重连中，忽略重复请求");
            return;
        }

        _restarting = true;
        try
        {
            await RestartStreamCoreAsync();
        }
        finally
        {
            _restarting = false;
        }
    }

    private async System.Threading.Tasks.Task RestartStreamCoreAsync()
    {
        ShowStatus("正在按新参数重连…");
        _video.StopStream();
        await System.Threading.Tasks.Task.Delay(400);

        // HDR 开关可能刚变过（比如 PyroWave 降级 SDR）：交换链格式必须跟着切，
        // 否则 SDR 内容仍画进 10-bit HDR 交换链 → 过曝/错色
        _video.SetHdrOutput(_settings.HdrMode != 0);

        var rc = _video.StartStream(
            _host, _settings.Width, _settings.Height, _settings.Fps, _settings.BitrateKbps,
            _appId, _settings.Codec, _settings.HdrMode, _settings.HostPort, _settings.HostCertSha256);

        // 重连会把主机侧的光标模式重置成默认值（视频内合成），必须重新申请一次本地光标，
        // 否则画面里会重新出现"远程光标"
        _cursorModeApplied = false;
        _cursorModeAttempts = 0;
        _appliedCursorShape = -1;

        if (rc == 0)
        {
            _ = DispatcherQueue.TryEnqueue(ApplyRemoteCursorMode);
        }

        StreamText.Text = rc == 0
            ? $"已按新参数重连：{_settings.Width}×{_settings.Height} · {_settings.BitrateKbps / 1000.0:F0} Mbps…"
            : $"MS_Start 失败：{rc}";
    }

    /// <summary>把设置里的透明度 / 位置应用到性能浮窗。</summary>
    private bool _cursorModeApplied;
    private int _cursorModeAttempts;
    private readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private int _appliedCursorShape = -1;

    private void CursorTimer_Tick(object? sender, object e)
    {
        if (!_cursorModeApplied || _video is null)
        {
            return;
        }

        var state = _video.GetCursorState();

        if (!state.Visible)
        {
            NativeMouse.HideStreamCursor();
            return;
        }

        if (state.ShapeId != _appliedCursorShape)
        {
            var pixels = _video.GetCursorShape();
            if (pixels is not null &&
                NativeMouse.SetStreamCursor(pixels, state.Width, state.Height, state.HotX, state.HotY))
            {
                _appliedCursorShape = state.ShapeId;
            }
        }
        else
        {
            NativeMouse.ReapplyStreamCursor();
        }
    }
    /// <summary>连接成功后把光标模式切到「本地渲染」：主机不再把光标画进视频（Parsec 式）。</summary>
    /// <summary>低级键盘钩子回调：Win 键本地吞掉、转发给主机（否则会弹本地开始菜单、主机会卡住 Win）。</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativeMouse.POINT point);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out WinRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out WinRect rect);

    private bool _firstFrameShown;
    private GamepadInput? _gamepad;
    private DispatcherTimer? _perfCardTimer;   // 已停用：性能卡片改由 WinUI PerfOverlay 承载
    private bool _closed;   // StreamWindow 已关闭：所有定时器回调必须提前退出
    private DispatcherTimer? _renderWatchdog;   // Rendering 停摆时的兜底驱动
    private long _lastCompositionTickMs;        // 只由 CompositionTarget.Rendering 更新
    private long _lastRenderTickMs;             // RenderTick 心跳（跨线程用 Interlocked）
    private long _lastPumpWarnMs;               // 渲染泵停摆日志节流
    private DispatcherTimer? _clipboardTimer;        // 轮询主机剪贴板
    private bool _clipboardHooked;
    private bool _suppressClipboardSend;
    private string _lastClipboardText = string.Empty;
    private int _clipboardChangeToken;

    private bool _testResDone;
    private VideoSurface.PanelApplyDelegate? _panelApplyDelegate;

    private bool _hudGearInitialized;

    private IntPtr _streamHwnd;
    // 默认用 Win32 弹窗渲染（光标可控、HUD 可用）；设 ML_CHILDVIDEO=0 退回纯 WinUI3
    private readonly bool _useChildVideo = Environment.GetEnvironmentVariable("ML_CHILDVIDEO") != "0";

    // 纯 Win32 串流窗口（Mica 背景）；设 ML_WIN32_STREAM=0 退回原来的弹窗方案
    private readonly bool _useWin32Stream = Environment.GetEnvironmentVariable("ML_WIN32_STREAM") != "0";

    private bool _childVideoCreated;

    /// <summary>WM_SETCURSOR 回调：把主机推来的光标形状/可见性应用到系统指针。</summary>
    private bool OnStreamSetCursor(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != WindowSubclass.WmSetCursor || _video is null)
        {
            return false;
        }

        var state = _video.GetCursorState();
        if (!state.Visible)
        {
            NativeMouse.HideStreamCursor();
            return true;
        }

        if (state.ShapeId != _appliedCursorShape)
        {
            var pixels = _video.GetCursorShape();
            if (pixels is not null &&
                NativeMouse.SetStreamCursor(pixels, state.Width, state.Height, state.HotX, state.HotY))
            {
                _appliedCursorShape = state.ShapeId;
            }
        }
        else
        {
            NativeMouse.ReapplyStreamCursor();
        }

        return true;
    }
    /// <summary>启动"游戏内自动锁定"检测（250ms）。</summary>
    private void StartPointerAutoLock()
    {
        _pointerTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        if (_pointerTimer.IsEnabled)
        {
            return;
        }

        _pointerTimer.Tick += PointerAutoLock_Tick;
        _pointerTimer.Start();
    }

    private void PointerAutoLock_Tick(object? sender, object e)
    {
        if (_closed || _demo || _video is null)
        {
            _pointerTimer?.Stop();
            return;
        }

        var state = _video.GetCursorState();

        // 诊断：每 2 秒一刀
        {
            var nowTick = Environment.TickCount64;
            if (nowTick - _lastCursorDiagTick > 2000)
            {
                _lastCursorDiagTick = nowTick;
                ChildDiag($"cursorTick visible={state.Visible} locked={_pointerLocked} applied={_cursorModeApplied}");
            }
        }

        // 主机光标可见性会抖（光标更新间隔/拖动窗口时的短暂隐藏），
        // 直接按单拍切会让锁定/解锁来回跳 → 必须连续 750ms（3 拍）确认才进锁定。
        // 鼠标有键按着时（拖窗口、框选）一律不累计：这种场景主机光标本来就会短暂隐藏，
        // 一旦误进锁定，相对位移会把指针甩到很远的地方。
        if (!state.Visible && _video.GetMouseButtons() == 0)
        {
            _cursorHiddenTicks++;
        }
        else
        {
            _cursorHiddenTicks = 0;
        }

        // 主机不画光标 → 游戏内（游戏把指针藏了）→ 锁定：相对位移 + 夹在画面内 + 隐藏本地光标
        // 主机画光标   → 桌面 / 有 UI 的应用 → 解锁，鼠标自由移到串流窗口外
        if (_cursorHiddenTicks >= 3 && !_pointerLocked)
        {
            if (TryEnterPointerLock(force: false, gameAuto: true))
            {
                ChildDiag("pointerLock=1（主机光标隐藏 → 游戏内，自动锁定）");
            }
        }
        else if (state.Visible && _pointerLocked && !_pointerLockForced)
        {
            ExitPointerLock("host cursor visible（桌面/UI）");
        }
    }

    private bool OnStreamKeyHook(int vk, bool isDown)
    {
        if (_video is null || !_isActive)
        {
            return false;
        }

        if (vk is NativeKeyboardHook.VkLeftWin or NativeKeyboardHook.VkRightWin)
        {
            _video.SendKey(vk, isDown);
            return true;
        }

        return false;
    }
    private void ApplyRemoteCursorMode()
    {
        if (_cursorModeApplied || _demo || _video is null)
        {
            return;
        }

        var features = _video.HostFeatures;
        if ((features & 0x40) == 0)
        {
            // 主机不支持 LI_FF_CURSOR_SHAPE：只能继续用视频里的光标
            return;
        }

        // 原生窗口模式一律用本地光标：零延迟，形状由 WM_SETCURSOR 同步
        var wantLocal = _useChildVideo || (_settings.AbsoluteMouse && _settings.HideRemoteCursor);
        var rc = _video.SetCursorMode(wantLocal ? 1 : 0);
        _cursorModeAttempts++;
        if (rc == 0 && wantLocal)
        {
            _cursorModeApplied = true;

            // Win32 窗口模式：形状同步交给视频窗口自己的 WM_SETCURSOR。
            // 这个 33ms 定时器是从 UI 线程 SetCursor 的，全局生效 —— 会连带主窗口一起闪。
            if (_useChildVideo && !_useWin32Stream)
            {
                _cursorTimer.Tick += CursorTimer_Tick;
                _cursorTimer.Start();
            }

            // 游戏内自动锁定：Win32 窗口模式下 _cursorTimer 不启动，
            // 所以单独一个 timer（250ms），所有模式都跑。
            StartPointerAutoLock();

            // 3 秒后记一笔：主机到底有没有推光标更新（诊断用）
            DispatcherQueue.TryEnqueue(async () =>
            {
                await System.Threading.Tasks.Task.Delay(3000);
                if (_video is null)
                {
                    return;
                }

                var state = _video.GetCursorState();
                try
                {
                    var pixels = _video.GetCursorShape();
                    var alpha = 0;
                    if (pixels is not null)
                    {
                        for (var k = 3; k < pixels.Length; k += 4)
                        {
                            if (pixels[k] != 0) { alpha++; }
                        }
                    }

                    DiagLog.Write("cursor-diag.log",
                        $"updates={_video.CursorUpdateCount} visible={state.Visible} shape={state.ShapeId} {state.Width}x{state.Height} bytes={pixels?.Length ?? 0} alpha={alpha} hot={state.HotX},{state.HotY}");
                }
                catch
                {
                }
            });
        }
        else if (rc != 0)
        {
            if (_cursorModeAttempts >= 5)
            {
                _cursorModeApplied = true;
                StreamText.Text = $"光标模式切换失败：{rc}";
            }
        }
        else
        {
            _cursorModeApplied = true;   // 显式要"视频内合成"，切一次就够
        }
    }
    // ---------------- 剪贴板同步（Sunshine 0x5508） ----------------
    // 主机 → 客户端：控制流回调入队，这里 700ms 轮询一次，写系统剪贴板。
    // 客户端 → 主机：Clipboard.ContentChanged 触发时发送。两边都记住最后处理的文本，避免回声。
    /// <summary>设置保存后实时跟随：材质下拉框一改，正在串流的窗口立刻换材质。</summary>
    private void OnSettingsSaved(StreamSettings saved)
    {
        if (_closed)
        {
            return;
        }

        if (saved.BackdropKind == _settings.BackdropKind)
        {
            return;
        }

        _settings.BackdropKind = saved.BackdropKind;

        try
        {
            _video?.SetBackdrop(saved.BackdropKind);
            ChildDiag($"backdrop → {saved.BackdropKind}");
        }
        catch
        {
        }
    }

    // ---------------- 断线自动重连 ----------------
    // 远端退出 Sunshine / 网络中断 → StreamStats().Connected 变 false。
    // 连续重连 MaxReconnectAttempts 次仍失败 → 关闭串流并在主窗口弹错误提示。
    private void StartConnectionWatch()
    {
        if (_demo)
        {
            return;
        }

        // 断线判定间隔：500ms（原来 800ms，用户要求更跟手）
        _connWatch ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        if (!_connWatch.IsEnabled)
        {
            _connWatch.Tick += ConnectionWatchTick;
            _connWatch.Start();
        }
    }

    /// <summary>
    /// 重连恢复后催 IDR：主机在会话刚恢复时可能不主动发关键帧（HEVC 下画面一片绿/黑）。
    /// 每 2 秒请求一次，最多 4 次；期间一旦有帧（Fps > 1）就停。
    /// </summary>
    private void StartIdrRecovery()
    {
        if (_video is null)
        {
            return;
        }

        _idrRetryLeft = 4;
        try { _video.RequestIdrFrame(); } catch { }
        ChildDiag("reconnect: 请求 IDR（第 1 次）");

        _idrTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        // 每次重连都重新绑定会叠加多个 handler（日志里「画面已恢复」连打 2~3 次）
        _idrTimer.Tick -= IdrRetryTick;
        _idrTimer.Tick += IdrRetryTick;
        if (!_idrTimer.IsEnabled)
        {
            _idrTimer.Start();
        }
    }

    private void IdrRetryTick(object? sender, object e)
    {
        if (_closed || _video is null)
        {
            _idrTimer?.Stop();
            return;
        }

        // 已经有帧在走，说明 IDR 到了
        float fps = 0;
        try { fps = _video.GetPerf().Fps; } catch { }
        if (fps > 1)
        {
            _idrTimer?.Stop();
            _idrRetryLeft = 0;
            ChildDiag($"reconnect: 画面已恢复（fps={fps:F0}）");
            return;
        }

        if (--_idrRetryLeft <= 0)
        {
            _idrTimer?.Stop();
            ChildDiag("reconnect: IDR 重试耗尽，仍未收到画面");
            ShowStatus("重连后未收到画面，如仍为绿/黑屏请退出串流重进");
            return;
        }

        try { _video.RequestIdrFrame(); } catch { }
        ChildDiag($"reconnect: 再次请求 IDR（剩余 {_idrRetryLeft}）");
    }

    private async void ConnectionWatchTick(object? sender, object e)
    {
        if (_closed || _demo || _video is null || _reconnecting || _gaveUpReconnect || !_firstFrameShown)
        {
            return;
        }

        // StartStream 只是启动线程，native 侧握手还要几秒：这段时间不判「断线」，
        // 但**不能**挡住「恢复」判定（否则包回来了还要干等 8 秒才收遮罩）。
        var inGrace = Environment.TickCount64 < _reconnectGraceUntil;

        bool connected;
        bool stalled;
        try
        {
            var (packets, _, isConnected) = _video.StreamStats();
            connected = isConnected;

            // 断网时 MLC 要等 TCP 超时（约 10 秒）才报断开，先用「包数停滞」快速判定
            var nowTick = Environment.TickCount64;
            if (packets != _lastPackets)
            {
                // StartStream 会把 native 的包计数清零：那不是「新包到达」，
                // 否则一启动就误判"已恢复"，遮罩闪一下又弹回来。
                _packetsGrew = packets > _lastPackets;
                _lastPackets = packets;
                _lastPacketsTick = nowTick;
                if (packets > 0)
                {
                    _gotPacketsThisSession = true;
                }
            }

            // 首帧还没来时不算停滞（启动阶段本来就没包）
            // 本轮会话还没收到过任何包（刚重连、等首帧）时不能算停滞，
            // 否则 1.5 秒就判一次断线 → StopStream 打断刚建立的会话（Control stream 10004）→ 无限重连循环。
            stalled = _wasConnected && _gotPacketsThisSession && _lastPacketsTick > 0 &&
                      nowTick - _lastPacketsTick > StallMs;
        }
        catch (Exception ex)
        {
            ChildDiag($"watch: StreamStats 异常 {ex.GetType().Name} {ex.Message}");
            return;
        }

        // 「健康」= 本轮会话收到过包、且不是停滞状态。
        // 不再强依赖 connected：重连收尾/并发时 g_connected 会短暂为 false，
        // 若拿它当必要条件，会出现「画面已经恢复、遮罩却不消失」。
        // 断网时靠 stalled 判定，所以这里放宽是安全的。
        // 分辨率切换中（主机重建编码器）→ 停流是预期行为，不判断线
        if (Environment.TickCount64 < _resolutionSwitchUntil)
        {
            stalled = false;
        }

        var healthy = _gotPacketsThisSession && !stalled && (connected || _packetsGrew);

        // 恢复条件：健康，或者本轮重连之后确实有新包（排除包计数归零造成的假恢复）。
        // 第二支也必须要求 connected —— 否则 native 已断开、收尾期包计数还在涨时会假恢复。
        if (healthy || (_reconnectAttempts > 0 && _gotPacketsThisSession && !stalled &&
                        _lastPackets > 0 && _lastPacketsTick > _reconnectStartTick))
        {
            // 注意：不能用 _wasConnected 判断 —— 进入重连时它已被置 false，
            // 用它做条件会导致「已恢复连接」的隐藏逻辑永远不执行，遮罩卡住不消失。
            _healthyTicks++;
            var stable = _healthyTicks >= 2;

            // 关键：attempts 必须在「连续 2 拍健康」这一拍才清零。
            // 原来在下面无条件清零，导致下一拍条件 _reconnectAttempts > 0 恒假，
            // HideReconnectOverlay 永远不执行 → 画面出来了遮罩还在。
            if (stable)
            {
                _consecutiveFailures = 0;
                _firstFailTick = 0;
            }

            if (stable && _overlayVisible)
            {
                ChildDiag($"reconnect: 已恢复连接（连续 {_healthyTicks} 拍健康）");

                // 恢复时直接收遮罩 + 轻提示，不再用整屏遮罩换文案（那会闪）
                HideReconnectOverlay();
                HideStatus();
                ReconnectRing.IsActive = false;
                try { _video?.SetToast("已重新连接", 2000); } catch { }

                // 重连后主机可能迟迟不发 IDR（HEVC 下表现就是一片绿/黑），主动催几次
                StartIdrRecovery();
            }

            _wasConnected = true;
            if (stable)
            {
                _reconnectAttempts = 0;
            }

            return;
        }

        // 诊断：画面没恢复时每 2 秒打一行状态（定位遮罩卡住）
        if (_reconnectAttempts > 0 &&
            Environment.TickCount64 - _lastWatchDiagTick > 2000)
        {
            _lastWatchDiagTick = Environment.TickCount64;
            ChildDiag($"watch: connected={connected} stalled={stalled} " +
                      $"gotPkt={_gotPacketsThisSession} pkt={_lastPackets} grew={_packetsGrew} " +
                      $"静默={(Environment.TickCount64 - _lastPacketsTick)}ms attempts={_reconnectAttempts} " +
                      $"healthy={healthy}");
        }

        if (inGrace)
        {
            return;   // 建连宽限期内不判「断线」（恢复判定在上面，不受影响）
        }

        if (!_wasConnected && _reconnectAttempts == 0)
        {
            return;   // 还没连上过，不当作断线
        }

        // 重连后正在等首帧：这段时间不判「断线」（会循环），但 native 已经明确失败
        // （MS_Status == -1，例如 serverinfo 连不上）时不要干等，立刻进入下一轮重试。
        int nativeState = 0;
        try
        {
            nativeState = _video!.StreamStatus().State;
        }
        catch
        {
        }

        if (_reconnectAttempts > 0 && !_gotPacketsThisSession && nativeState == 1 &&
            Environment.TickCount64 - _reconnectStartTick < 15000)
        {
            return;
        }

        ChildDiag($"reconnect: 判定断线 connected={connected} stalled={stalled} " +
                    $"lastPkt={_lastPackets} 静默={(Environment.TickCount64 - _lastPacketsTick)}ms");

        _wasConnected = false;   // 重连期间不接受"断线"判定，等宽限期过或真正连上
        _reconnectStartTick = Environment.TickCount64;
        _gotPacketsThisSession = false;
        _lastPacketsTick = 0;
        _healthyTicks = 0;
        _reconnecting = true;
        try
        {
            _reconnectAttempts++;
            ChildDiag($"reconnect: 第 {_reconnectAttempts} 次尝试");

            _consecutiveFailures++;
            if (_firstFailTick == 0)
            {
                _firstFailTick = Environment.TickCount64;
            }

            // 用户要求：重连 5 次仍失败就结束串流（不再无限重试）
            var giveUp = _consecutiveFailures >= MaxReconnectAttempts;
            if (giveUp)
            {
                _gaveUpReconnect = true;
                _connWatch?.Stop();
                ChildDiag("reconnect: 超出次数，结束串流");

                var host = _host;
                var message = $"与 {host} 的连接已中断，自动重连 {MaxReconnectAttempts} 次仍未成功，串流已结束。\n"
                            + "请检查主机是否退出 Sunshine、网络是否可达，然后重新连接。";

                HideReconnectOverlay();
                try { Close(); } catch { }
                var main = MainWindow.Instance;
                if (main is not null)
                {
                    await main.ShowErrorAsync("串流连接中断", message);
                }
                return;
            }

            // 只用整屏遮罩提示，别再叠一个 StatusOverlay 小卡片
            ShowReconnectOverlay(
                $"连接中断，正在重新连接…（{_reconnectAttempts}/{MaxReconnectAttempts}）",
                string.Empty);

            // 主机重启/断网时 StopStream 会等 TCP 超时，放后台线程，别卡住 UI
            var videoForStop = _video;
            if (videoForStop is not null)
            {
                try
                {
                    var stopTask = System.Threading.Tasks.Task.Run(() => videoForStop.StopStream());
                    var winner = await System.Threading.Tasks.Task.WhenAny(
                        stopTask,
                        System.Threading.Tasks.Task.Delay(5000));
                    if (winner != stopTask)
                    {
                        ChildDiag("reconnect: StopStream 超过 5s 未返回（native join 可能卡住）");
                    }
                }
                catch (Exception ex)
                {
                    ChildDiag($"reconnect: StopStream 异常 {ex.Message}");
                }
            }

            // StopStream 内部已同步 join 完成，这里只需给主机侧一点收尾时间
            await System.Threading.Tasks.Task.Delay(150);

            if (_closed || _video is null)
            {
                return;
            }

            // 同理：StartStream 会等主机握手，主机重启期间可能卡很久
            var videoForStart = _video;
            if (videoForStart is null)
            {
                return;
            }

            var settings = _settings;
            // HDR 开关可能变过：交换链要跟着切（SDR 内容画进 HDR 交换链会过曝）
            videoForStart.SetHdrOutput(settings.HdrMode != 0);
            var rc = await System.Threading.Tasks.Task.Run(() => videoForStart.StartStream(
                _host, settings.Width, settings.Height, settings.Fps, settings.BitrateKbps,
                _appId, settings.Codec, settings.HdrMode, settings.HostPort, settings.HostCertSha256));

            ChildDiag($"reconnect: StartStream rc={rc}");
            if (rc == 0)
            {
                _sessionStartTick = Environment.TickCount64;
                _reconnectGraceUntil = _sessionStartTick + 3000;   // 建连宽限期（只防误判断线，恢复不等它）
            }
            else
            {
                // native 还在收尾（g_busy / MS_Init 返回 -1）：退避再试，别快速重试打转
                ChildDiag($"reconnect: StartStream rc={rc}，退避 2s 后继续");
                await System.Threading.Tasks.Task.Delay(2000);
            }

            // 重连后主机的光标模式会重置，重新申请本地光标
            _cursorModeApplied = false;
            _cursorModeAttempts = 0;
            _appliedCursorShape = -1;
            if (rc == 0)
            {
                DispatcherQueue.TryEnqueue(ApplyRemoteCursorMode);
            }
        }
        catch (Exception ex)
        {
            ChildDiag($"reconnect: 异常 {ex.Message}");
        }
        finally
        {
            _reconnecting = false;
        }
    }

    private void StartClipboardSync()
    {
        if (_clipboardHooked)
        {
            return;
        }

        _clipboardHooked = true;

        try { Clipboard.ContentChanged += Clipboard_ContentChanged; } catch { }

        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _clipboardTimer.Tick += (_, _) => PollHostClipboard();
        _clipboardTimer.Start();
    }

    private void Clipboard_ContentChanged(object? sender, object e)
    {
        if (_suppressClipboardSend || _video is null)
        {
            return;
        }

        var token = ++_clipboardChangeToken;
        _ = DebouncedSendClipboardAsync(token);
    }


    /// <summary>复制时 ContentChanged 常常连发好几次，等 150ms 只处理最后一次。</summary>
    private async Task DebouncedSendClipboardAsync(int token)
    {
        await Task.Delay(150);
        if (token != _clipboardChangeToken)
        {
            return;
        }

        await SendLocalClipboardAsync();
    }

    private async Task SendLocalClipboardAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (content is null)
            {
                return;
            }


            // 图片优先（复制截图时剪贴板里通常同时有位图和一段文本描述）
            if (_settings.ClipboardImageSync && content.Contains(StandardDataFormats.Bitmap))
            {
                var png = await EncodeClipboardImagePngAsync(content);
                if (png is { Length: > 0 })
                {
                    if (png.Length > 65000)
                    {
                        // 超过控制帧上限：先传 HTTPS blob，再发 kind=3 引用
                        await UploadClipboardImageAsync(png);
                    }
                    else
                    {
                        var imageRc = _video?.SendClipboardPng(png) ?? -1;
                        ChildDiag($"clipboard → host image {png.Length} bytes rc={imageRc}");
                    }
                    return;
                }
            }

            if (!content.Contains(StandardDataFormats.Text))
            {
                return;
            }

            var text = await content.GetTextAsync();
            if (string.IsNullOrEmpty(text) || text == _lastClipboardText)
            {
                return;
            }

            _lastClipboardText = text;
            var rc = _video?.SendClipboardText(text) ?? -1;
            ChildDiag($"clipboard → host {text.Length} chars rc={rc}");
        }
        catch
        {
            // 剪贴板被别的程序占着之类的，忽略
        }
    }

    /// <summary>把剪贴板里的位图编码成 PNG（失败返回 null）。</summary>
    private static async Task<byte[]?> EncodeClipboardImagePngAsync(DataPackageView content)
    {
        try
        {
            var reference = await content.GetBitmapAsync();
            using var input = await reference.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(input);
            using var software = await decoder.GetSoftwareBitmapAsync();

            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetSoftwareBitmap(software);
            await encoder.FlushAsync();

            output.Seek(0);
            var bytes = new byte[output.Size];
            await output.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把主机推来的 PNG 写进系统剪贴板。</summary>
    private async Task SetClipboardImageAsync(byte[] png)
    {
        try
        {
            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);

            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));

            _suppressClipboardSend = true;
            try
            {
                Clipboard.SetContent(package);
            }
            finally
            {
                DispatcherQueue.TryEnqueue(() => _suppressClipboardSend = false);
            }
        }
        catch
        {
        }
    }

    /// <summary>大图：先 POST 到主机的 /api/v1/clipboard/blob，再发 kind=3 引用。</summary>
    private async Task UploadClipboardImageAsync(byte[] png)
    {
        try
        {
            var cert = CredStore.CrtPath;
            var key = CredStore.KeyPath;
            var host = _host;

            var (id, error) = await Task.Run(() =>
            {
                var ok = NativeTls.TryUploadBlob(host, _settings.HostPort - 5, "image/png", png, cert, key, out var blobId, out var err);
                return ok ? (Id: blobId, Error: string.Empty) : (Id: string.Empty, Error: err);
            });

            if (string.IsNullOrEmpty(id))
            {
                ChildDiag($"clipboard → host image 上传失败：{error}");
                return;
            }

            var json = $"{{\"id\":\"{id}\",\"mime\":\"image/png\",\"size\":{png.Length}}}";
            var rc = _video?.SendClipboardRef(json) ?? -1;
            ChildDiag($"clipboard → host image {png.Length} bytes via blob id={id} rc={rc}");
        }
        catch (Exception ex)
        {
            ChildDiag($"clipboard → host image 上传异常：{ex.Message}");
        }
    }

    /// <summary>收到 kind=3 引用：按 id 从 HTTPS blob 下载，图片就写进系统剪贴板。</summary>
    private async Task DownloadClipboardRefAsync(string json)
    {
        try
        {
            var id = NativeTls.ExtractJsonString(json, "id");
            var mime = NativeTls.ExtractJsonString(json, "mime");
            if (string.IsNullOrEmpty(id))
            {
                ChildDiag($"clipboard ← host ref 里没有 id：{json}");
                return;
            }

            var cert = CredStore.CrtPath;
            var key = CredStore.KeyPath;
            var host = _host;

            var (bytes, error) = await Task.Run(() =>
            {
                var ok = NativeTls.TryDownloadBlob(host, _settings.HostPort - 5, id, cert, key, out var data, out var err);
                return ok ? (Bytes: data, Error: string.Empty) : (Bytes: Array.Empty<byte>(), Error: err);
            });

            if (bytes.Length == 0)
            {
                ChildDiag($"clipboard ← host ref 下载失败：{error}");
                return;
            }

            if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                if (!_settings.ClipboardImageSync)
                {
                    return;
                }

                await SetClipboardImageAsync(bytes);
                ChildDiag($"clipboard ← host image {bytes.Length} bytes (blob id={id})");
                return;
            }

            ChildDiag($"clipboard ← host ref mime={mime}（文件同步已移除，忽略 {bytes.Length} 字节）");
        }
        catch (Exception ex)
        {
            ChildDiag($"clipboard ← host ref 异常：{ex.Message}");
        }
    }

    private async void PollHostClipboard()
    {
        try
        {
            var item = _video.PollClipboard();
            if (item is null)
            {
                return;
            }

            var (kind, payload) = item.Value;
            if (payload.Length == 0)
            {
                return;
            }

            if (kind == 2)
            {
                // PNG 图片：设置里关掉就直接丢掉
                if (!_settings.ClipboardImageSync)
                {
                    return;
                }

                await SetClipboardImageAsync(payload);
                ChildDiag($"clipboard ← host image {payload.Length} bytes");
                return;
            }
            if (kind == 3)
            {
                // 图片/文件各自的开关在 DownloadClipboardRefAsync 里按 mime 判断
                await DownloadClipboardRefAsync(System.Text.Encoding.UTF8.GetString(payload));
                return;
            }
            if (kind == 4)
            {
                // 主机复制的文件（offer）：放进剪贴板，粘贴时才传输。
                // 期间抑制剪贴板监听，避免把主机推来的列表又当成"本地复制"发回去（回环）
                _suppressFileOfferUntil = DateTime.UtcNow.AddSeconds(4);
                _ = ReceiveHostFilesAsync(System.Text.Encoding.UTF8.GetString(payload));
                return;
            }
            if (kind == 5)
            {
                // 主机粘贴了我们在客户端复制的文件：按 offset 读本地文件并 POST 回去
                var request = System.Text.Encoding.UTF8.GetString(payload);
                var host = _host;
                var httpsPort = _settings.HostPort - 5;
                _ = Task.Run(() => HostFileOffer.HandleChunkRequest(request, host, httpsPort));
                return;
            }

            if (kind != 1)
            {
                return;
            }

            var text = System.Text.Encoding.UTF8.GetString(payload);
            if (string.IsNullOrEmpty(text) || text == _lastClipboardText)
            {
                return;
            }

            _lastClipboardText = text;

            // 写系统剪贴板：期间抑制回发，避免"主机→本地→又发回主机"的回声
            _suppressClipboardSend = true;
            try
            {
                var package = new DataPackage();
                package.SetText(text);
                Clipboard.SetContent(package);
            }
            finally
            {
                DispatcherQueue.TryEnqueue(() => _suppressClipboardSend = false);
            }

            ChildDiag($"clipboard ← host {text.Length} chars");
        }
        catch
        {
        }
    }


    private bool _fileTransferBusy;

    /// <summary>
    /// 主机通过剪贴板帧 kind=4 推来的文件 offer：解析 → 下载到
    /// 下载\Moonlight For PC\&lt;主机&gt;-&lt;时间&gt;，进度用画面内 toast 提示。
    /// 协议见 foundation-sunshine src/file_transfer/file_transfer.h。
    /// </summary>
    private DateTime _suppressFileOfferUntil = DateTime.MinValue;

    /// <summary>
    /// 本地剪贴板里出现文件时，把列表发给主机（剪贴板帧 kind=4，客户端→主机方向）。
    /// 主机粘贴时再通过 kind=5 逐块来取，所以这里只发元数据，不传内容。
    /// </summary>
    private async void OnClipboardContentChanged(object? sender, object e)
    {
        try
        {
            if (_closed || _suppressClipboardSend || DateTime.UtcNow < _suppressFileOfferUntil)
            {
                return;
            }

            var content = Clipboard.GetContent();
            if (content is null || !content.Contains(StandardDataFormats.StorageItems))
            {
                return;
            }

            var items = await content.GetStorageItemsAsync();
            if (items is null || items.Count == 0)
            {
                return;
            }

            HostFileOffer.Logger ??= ChildDiag;
            HostFileOffer.MaxTotalBytes = _settings.FileTransferMaxMb <= 0
                ? 0
                : (long)_settings.FileTransferMaxMb * 1024 * 1024;
            var ok = await HostFileOffer.PublishAsync(items);
            ChildDiag($"file offer → host ok={ok} items={items.Count}");
            if (ok)
            {
                if (_settings.FileTransferNotifySuccess)
                {
                    _video.SetToast($"客户端成功复制{items.Count}个文件，粘贴时开始传输", 3000);
                }
            }
            else if (_settings.FileTransferMaxMb > 0)
            {
                _video.SetToast($"文件大小超过设定值（{_settings.FileTransferMaxMb}MB），将不会复制", 5000);
            }
        }
        catch (Exception ex)
        {
            ChildDiag($"file offer：监听异常 {ex.Message}");
        }
    }

    /// <summary>
    /// 主机推来的文件 offer（剪贴板帧 kind=4）：<b>不预先落盘</b>，只在剪贴板里登记文件名/大小
    /// （CF_HDROP 延迟渲染）；用户在自己这边粘贴时，系统才发 WM_RENDERFORMAT，
    /// 我们那时才从主机下载并交出真实路径。
    /// 协议见 foundation-sunshine src/file_transfer/file_transfer.h。
    /// </summary>
    private Task ReceiveHostFilesAsync(string json)
    {
        if (!FileTransfer.TryParseOffer(json, out var offer, out var parseError))
        {
            ChildDiag($"file transfer：offer 解析失败（{parseError}）");
            return Task.CompletedTask;
        }

        try
        {
            // 大小上限：超过设置值（默认 1 GB）整批忽略。大文件要传完才能粘贴，
            // 临时目录也吃不消，直接丢弃 + 提示比默默占满磁盘更可控。
            var maxMb = _settings.FileTransferMaxMb;
            if (maxMb > 0)
            {
                long total = offer.TotalSize;
                if (total <= 0)
                {
                    foreach (var f in offer.Files)
                    {
                        total += f.Size;
                    }
                }

                var limit = (long)maxMb * 1024 * 1024;
                if (total > limit)
                {
                    ChildDiag($"file transfer：忽略 offer id={offer.Id[..8]}… 大小 {total} 字节，" +
                              $"超过上限 {maxMb} MB");
                    _video.SetToast($"文件大小超过设定值（{maxMb}MB），将不会复制", 6000);
                    return Task.CompletedTask;
                }
            }

            // 相对路径 → offer 索引（目录条目也要登记，粘贴时按原文件夹树还原）
            var indexByRel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var clipboardItems = new List<(string RelPath, bool IsDir)>();
            var fileCount = 0;

            for (var i = 0; i < offer.Files.Count; i++)
            {
                var entry = offer.Files[i];
                var rel = entry.Path.Replace('\\', '/').Trim('/');
                if (rel.Length == 0 || !indexByRel.TryAdd(rel, i))
                {
                    continue;
                }

                clipboardItems.Add((rel, entry.Dir));
                if (!entry.Dir)
                {
                    fileCount++;
                }
            }

            if (fileCount == 0)
            {
                ChildDiag("file transfer：offer 里没有可粘贴的文件");
                return Task.CompletedTask;
            }

            // 只放虚拟剪贴板，**不预先下载**：Explorer 粘贴时才通过 RemoteFileStream
            // 按需从主机拉数据（HostDownloadStream），它自己的复制窗口就是进度条。
            WindowsVirtualClipboard.Logger = ChildDiag;

            var host = _host;
            var httpsPort = _settings.HostPort - 5;
            var notify = _settings.FileTransferNotifySuccess;
            var files = fileCount;

            var clipboard = new WindowsVirtualClipboard();
            foreach (var (rel, isDir) in clipboardItems)
            {
                if (!indexByRel.TryGetValue(rel, out var idx))
                {
                    continue;
                }

                var entry = offer.Files[idx];
                if (entry.Dir)
                {
                    clipboard.Add(rel, 0, true);
                    continue;
                }

                var fileIndex = idx;
                var fileSize = entry.Size;
                clipboard.Add(rel, fileSize, false, null, () => new HostDownloadStream(
                    host,
                    httpsPort,
                    $"/api/v1/file-transfer/{offer.Id}/{fileIndex}",
                    fileSize));
            }

            ChildDiag($"file transfer：虚拟剪贴板 entries={clipboardItems.Count} files={files}");
            var hr = clipboard.Publish();

            if (hr != 0)
            {
                ChildDiag($"file transfer：虚拟剪贴板失败（hr=0x{hr:X8}）");
                _video.SetToast("放入剪贴板失败，请复制文件后重试", 5000);
            }
            else if (notify)
            {
                _video.SetToast($"主机端成功复制{files}个文件，粘贴时开始传输", 5000);
            }




        }
        catch (Exception ex)
        {
            ChildDiag($"file transfer：放剪贴板异常 {ex.Message}");
            _video.SetToast("接收文件信息失败：" + ex.Message, 5000);
        }

        return Task.CompletedTask;
    }

    private static void ChildDiag(string text)
    {
        if (!MainWindow.LoggingEnabled)
        {
            return;
        }

        DiagLog.Write("childdiag.log", text);
    }
    /// <summary>把原生子窗口摆到视频矩形上（含信箱留边）。</summary>
    private void UpdateChildVideoRect()
    {
        ChildDiag($"UpdateChildVideoRect: use={_useChildVideo} created={_childVideoCreated} host={VideoHost.ActualWidth:F0}x{VideoHost.ActualHeight:F0}");
        if (!_useChildVideo || VideoHost.ActualWidth < 2 || VideoHost.ActualHeight < 2)
        {
            return;
        }

        // 纯 Win32 串流窗口：视频由它自己承载，不需要摆位置
        if (_useWin32Stream)
        {
            if (_childVideoCreated)
            {
                return;
            }

            // 0,0 = 由原生按主屏工作区（物理像素）的 70% 计算
            var winW = 0;
            var winH = 0;
            _video ??= VideoSurface.CreateWin32Stream();
            // HDR 输出必须在建串流窗口之前告诉原生层（决定交换链格式与色彩空间）
            _video.SetHdrOutput(_settings.HdrMode != 0);
            var rc2 = _video.CreateStreamWindow($"Moonlight 串流 - {_host}", winW, winH);
            ChildDiag($"CreateStreamWindow rc={rc2}");

            if (rc2 == 0)
            {
                _video.SetBackdrop(_settings.BackdropKind);   // 串流窗口材质跟主窗口一致
                _video.SetLoggingEnabled(MainWindow.LoggingEnabled);   // 跟随设置页的诊断日志开关
                _video.SetMoveCallback(RepositionPanelNow);   // 窗口一移动就实时挪面板
            }

            if (rc2 == 0)
            {
                _childVideoCreated = true;
                AppWindow.Hide();          // 串流窗口改成纯 Win32，WinUI 窗口收起来
                ApplyStreamWindowIcon();   // 原生窗口的图标
                StartChildStream();
            }
            else
            {
                StreamText.Text = $"Win32 串流窗口创建失败：{rc2}";
            }

            return;
        }

        var scale = VideoHost.XamlRoot?.RasterizationScale ?? 1.0;
        var origin = VideoHost.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
        var pt = new NativeMouse.POINT
        {
            X = (int)Math.Round(origin.X * scale),
            Y = (int)Math.Round(origin.Y * scale),
        };
        ClientToScreen(_streamHwnd, ref pt);

        var x = pt.X;
        var y = pt.Y;
        var w = (int)Math.Round(VideoHost.ActualWidth * scale);
        var h = (int)Math.Round(VideoHost.ActualHeight * scale);

        if (!_childVideoCreated)
        {
            _video = VideoSurface.CreateChildWindow(_streamHwnd, x, y, w, h);
            _childVideoCreated = _video is not null;
            if (!_childVideoCreated)
            {
                StreamText.Text = "原生子窗口创建失败";
                return;
            }

            StartChildStream();
            return;
        }

        _video?.MoveChild(x, y, w, h);
    }

    /// <summary>连接步骤文字：直接画在 HUD 层（视频之上），居中出现。</summary>
    private DispatcherTimer? _connectTimeoutTimer;
    private DispatcherTimer? _stageTimer;

    /// <summary>连接超时：到点还没首帧就提示并关掉串流窗口。</summary>
    private void StartConnectTimeout()
    {
        _connectTimeoutTimer?.Stop();
        // PyroWave 的 HDR 契约失败会卡在「启动音频流」，等 20 秒太久：8 秒就开始介入
        var timeout = _settings.Codec == 4 && _settings.HdrMode != 0
            ? TimeSpan.FromSeconds(8)
            : TimeSpan.FromSeconds(20);
        _connectTimeoutTimer = new DispatcherTimer { Interval = timeout };
        _connectTimeoutTimer.Tick += (_, _) =>
        {
            _connectTimeoutTimer?.Stop();
            if (_video is null || _childVideoCreated == false)
            {
                return;
            }

            // 已经出画面就不算超时
            if (_video.GetPerf().Fps > 0)
            {
                return;
            }

            // PyroWave + HDR：主机侧颜色契约不满足时会卡在"启动音频流"不出画面，
            // 这时先降级 SDR 重连一次，而不是直接判超时关闭
            if (!_hdrFallbackTried && _settings.HdrMode != 0 && _settings.Codec == 4)
            {
                _hdrFallbackTried = true;
                ChildDiag("连接超时（PyroWave + HDR），降级 SDR 重连");
                _video.SetToast("HDR 不受主机支持，已切换为 SDR", 4000);
                _settings.HdrMode = 0;
                _ = RestartStreamCoreAsync();
                StartConnectTimeout();   // 重新计时
                return;
            }

            _video.ShowWindowError("连接超时", "20 秒内没有收到视频画面，请检查主机是否在线或换一台试试。");
            Close();
        };
        _connectTimeoutTimer.Start();
    }

    /// <summary>连接建立期间轮询 native 阶段（RTSP 握手/控制流/视频流…）并显示在遮罩上。</summary>
    private void StartStagePolling()
    {
        if (!_useWin32Stream)
        {
            return;
        }

        _stageTimer?.Stop();
        _stageTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _stageTimer.Tick += (_, _) =>
        {
            if (_closed || _video is null)
            {
                _stageTimer?.Stop();
                return;
            }

            try
            {
                var (state, stage) = _video.StreamStatus();

                // 已经串流中：阶段文字不该再挂（否则重连后画面出来了，遮罩还写着「RTSP 握手」）
                if (state == 2)
                {
                    _stageTimer?.Stop();
                    _stageTimer = null;
                    _video.SetWindowStatus(string.Empty);
                    return;
                }

                // 只显示"正在建立"阶段的真实进度；idle/stopped 之类的占位不要刷到遮罩上
                if (state == 1 && !string.IsNullOrWhiteSpace(stage) && stage != "idle")
                {
                    _video.SetWindowStatus(stage);
                }

                // 阶段停滞检测：PyroWave + HDR 会永远卡在某个 stage，不等 20 秒超时
                if (state == 1 && stage == _lastStage)
                {
                    if (_stageStuckSince == 0)
                    {
                        _stageStuckSince = Environment.TickCount64;
                    }
                    else if (Environment.TickCount64 - _stageStuckSince > 6000 &&
                             _video.GetPerf().Fps <= 0 &&
                             !_hdrFallbackTried && _settings.HdrMode != 0 && _settings.Codec == 4)
                    {
                        _hdrFallbackTried = true;
                        ChildDiag($"阶段停滞 6s（{stage}），PyroWave + HDR 降级 SDR");
                        _video.SetToast("HDR 不受主机支持，已切换为 SDR", 4000);
                        _settings.HdrMode = 0;
                        _ = RestartStreamCoreAsync();
                        StartConnectTimeout();
                        return;
                    }
                }
                else
                {
                    _lastStage = stage;
                    _stageStuckSince = 0;
                }

                // 2 = 串流中，-1 = 失败：都不用再轮询
                if (state == 2 || state == -1)
                {
                    _stageTimer?.Stop();
                }

                // PyroWave + HDR：主机侧颜色契约不满足会直接结束视频会话
                // （PyroWave 的 HDR 合同要求捕获侧真的是 HDR），这里自动降级 SDR 重连一次
                if (state == -1 && !_hdrFallbackTried && _settings.HdrMode != 0 && _settings.Codec == 4)
                {
                    _hdrFallbackTried = true;
                    ChildDiag("HDR 会话失败（PyroWave），降级 SDR 重连");
                    _video?.SetToast("HDR 不受主机支持，已切换为 SDR", 4000);
                    _settings.HdrMode = 0;
                    _ = RestartStreamCoreAsync();
                }
            }
            catch
            {
                _stageTimer?.Stop();
            }
        };
        _stageTimer.Start();
    }
    private void StartChildStream()
    {
        if (_video is null)
        {
            return;
        }

        if (_demo)
        {
            // 原生子窗口模式也要能播演示流：直接把本地 H.264 当网络包喂进去，
            // 否则窗口里只有背景色（0 fps），本地就没法验证"面板遮挡视频"这类问题。
            var demoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "test-1080p60.h264");
            var started = _video.StartDemoFile(demoPath, 60.0);
            StreamText.Text = started ? "演示流（原生子窗口）" : $"演示流启动失败：{demoPath}";
            return;
        }

        // 窗口可能已经存在（复用），HDR 开关变了必须在这里同步交换链格式，
        // 否则 HdrMode=HLG 但交换链还是 8-bit SDR → HDR 内容按 SDR 输出 → 过曝
        _video.SetHdrOutput(_settings.HdrMode != 0);

        var rc = _video.StartStream(
            _host, _settings.Width, _settings.Height, _settings.Fps, _settings.BitrateKbps,
            _appId, _settings.Codec, _settings.HdrMode, _settings.HostPort, _settings.HostCertSha256);

        if (_useWin32Stream)
        {
            // 告诉原生窗口流的宽高比，窗口缩放时做 letterbox 而不是拉伸
            _video.SetVideoAspect(_settings.Width, _settings.Height);
            _video.SetWindowStatus(rc == 0
                ? "正在建立视频会话…"
                : $"启动失败：MS_Start 返回 {rc}");
            StartConnectTimeout();
            StartStagePolling();
        }

        StreamText.Text = rc == 0
            ? $"连接 {_host} · {_appTitle ?? "appid " + _appId}（{_settings.Width}×{_settings.Height}@{_settings.Fps}）…"
            : $"MS_Start 失败：{rc}";
    }
    private void ApplyPerfOverlayStyle()
    {
        PerfOverlay.Opacity = Math.Clamp(_settings.OverlayOpacity, 0.2, 1.0);

        switch (Math.Clamp(_settings.OverlayPosition, 0, 5))
        {
            case 0:
                PerfOverlay.HorizontalAlignment = HorizontalAlignment.Left;
                PerfOverlay.VerticalAlignment = VerticalAlignment.Top;
                PerfOverlay.Margin = new Thickness(12, 12, 0, 0);
                break;
            case 1:
                PerfOverlay.HorizontalAlignment = HorizontalAlignment.Center;
                PerfOverlay.VerticalAlignment = VerticalAlignment.Top;
                PerfOverlay.Margin = new Thickness(0, 12, 0, 0);
                break;
            case 2:
                PerfOverlay.HorizontalAlignment = HorizontalAlignment.Right;
                PerfOverlay.VerticalAlignment = VerticalAlignment.Top;
                PerfOverlay.Margin = new Thickness(0, 12, 12, 0);
                break;
            case 3:
                PerfOverlay.HorizontalAlignment = HorizontalAlignment.Left;
                PerfOverlay.VerticalAlignment = VerticalAlignment.Bottom;
                PerfOverlay.Margin = new Thickness(12, 0, 0, 12);
                break;
            case 4:
                PerfOverlay.HorizontalAlignment = HorizontalAlignment.Center;
                PerfOverlay.VerticalAlignment = VerticalAlignment.Bottom;
                PerfOverlay.Margin = new Thickness(0, 0, 0, 12);
                break;
            default:
                PerfOverlay.HorizontalAlignment = HorizontalAlignment.Right;
                PerfOverlay.VerticalAlignment = VerticalAlignment.Bottom;
                PerfOverlay.Margin = new Thickness(0, 0, 12, 12);
                break;
        }
    }
    private readonly DispatcherTimer _perfTimer = new();

    /// <summary>性能浮窗：0.5 s 刷新一次 fps / 编解码 / 网络 / 丢包 / 码率。</summary>
    private void PerfTimer_Tick(object? sender, object e)
    {
        if (_video is null)
        {
            return;
        }

        var p = _video.GetPerf();
        PerfFps.Text = $"{p.Fps:F0} fps";

        var decoder = _video.DecoderInfo;
        var (_, perfHw) = _video.GetVideoInfo();
        var perfAccel = perfHw ? "GPU" : "CPU";
        PerfCodec.Text = p.EncodeMs > 0
            ? $"{decoder} ({perfAccel}) · 编解码 {p.EncodeMs:F1} / {p.DecodeMs:F1} ms · 帧延迟 {p.FrameLatencyMs:F1} ms"
            : $"{decoder} ({perfAccel}) · 编解码 — / {p.DecodeMs:F1} ms · 帧延迟 {p.FrameLatencyMs:F1} ms";

        PerfRtt.Text = $"网络 {p.RttMs:F1} ms";
        PerfLoss.Text = $"丢包 {p.LossPercent:F1}%";
        PerfBitrate.Text = $"{p.BitrateKbps / 1000.0:F1} Mbps";

        if (_useChildVideo)
        {
            PerfOverlay.Visibility = Visibility.Collapsed;   // HUD 已经画在弹窗上了，别再显示一份
        }

        // 诊断钩子：ML_TEST_RES=1920x1080 → 首帧后自动请求一次控制流改分辨率
        if (_useWin32Stream && _childVideoCreated && _video is not null && !_testResDone && p.Fps > 0)
        {
            var spec = Environment.GetEnvironmentVariable("ML_TEST_RES");
            if (!string.IsNullOrWhiteSpace(spec))
            {
                _testResDone = true;
                var parts = spec.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out var tw) && int.TryParse(parts[1], out var th))
                {
                    var trc = _video.RequestResolution(tw, th);
                    ChildDiag($"TEST: RequestResolution({tw}x{th}) rc={trc}");
                    if (trc == 0)
                    {
                        _video.SetVideoAspect(tw, th);
                    }
                }
            }
        }

        // 标题栏菜单按钮（native 子窗口）被点击 → 带当前设置打开面板
        if (_useWin32Stream && _childVideoCreated && _video is not null &&
            _video.TakePanelOpenRequest())
        {
            _video.SetPanelApplyCallback(_panelApplyDelegate ??= new VideoSurface.PanelApplyDelegate(OnPanelApply));
            ShowFluentPanel();
        }

        // 纯 Win32 串流窗口：用户点关闭就结束这路串流
        if (_useWin32Stream && _childVideoCreated && _video is not null && p.Fps > 0 && !_firstFrameShown)
        {
            _firstFrameShown = true;
            // 断线看门狗改在串流启动成功时就会启动（见 StartChildStream），这里只兜底一次
            StartConnectionWatch();
            _video.SetWindowVideoReady(true);
            _video.SetWindowStatus(string.Empty);   // 首帧到了，把「正在建立视频会话…」遮罩收掉
            _stageTimer?.Stop();
            _connectTimeoutTimer?.Stop();
        }

        if (_useWin32Stream && _childVideoCreated && _video is not null && _video.IsStreamWindowClosed())
        {
            _video.DestroyStreamWindow();
            _childVideoCreated = false;
            Close();
            return;
        }
        // 子窗口（原生弹窗）模式：HUD 画在视频上
        if (_useChildVideo && _video is not null)
        {
            // 与浮窗版（perfcard）完全同一套项目/格式，按显示项目位控制
            _video.RefreshStreamSize();
            var hudParts = new List<string>(7);
            if ((_settings.OverlayItems & 64) != 0)
            {
                hudParts.Add(_video.StreamWidth > 0 && _video.StreamHeight > 0
                    ? $"{_video.StreamWidth}×{_video.StreamHeight}"
                    : $"{_settings.Width}×{_settings.Height}");
            }
            if ((_settings.OverlayItems & 1) != 0) { hudParts.Add($"{p.Fps:F0} fps"); }
            if ((_settings.OverlayItems & 2) != 0)
            {
                var (vc, hw) = _video.GetVideoInfo();
                var codecName = vc switch { 1 => "H264", 2 => "HEVC", 3 => "AV1", 4 => "PyroWave", _ => _settings.Codec == 2 ? "HEVC" : _settings.Codec == 1 ? "H264" : "AV1" };
                // HDR 内容：解码器后面带上传输函数（HEVC HLG (GPU) / HEVC HDR10 (GPU)），SDR 不加
                var hdrName = _video.GetHdrFormat() switch { 1 => "HDR10 ", 2 => "HLG ", 3 => "SDR10 ", _ => "" };
                hudParts.Add($"{codecName} {hdrName}({(hw ? "GPU" : "CPU")})");
            }
            if ((_settings.OverlayItems & 4) != 0) { hudParts.Add($"编码/解码：{p.EncodeMs:F1} ms/{p.DecodeMs:F1} ms"); }
            if ((_settings.OverlayItems & 4) != 0) { hudParts.Add($"帧延迟：{p.FrameLatencyMs:F1} ms"); }
            if ((_settings.OverlayItems & 8) != 0) { hudParts.Add($"网络：{p.RttMs:F1} ms"); }
            if ((_settings.OverlayItems & 16) != 0) { hudParts.Add($"丢包：{p.LossPercent:F1}%"); }
            if ((_settings.OverlayItems & 32) != 0) { hudParts.Add($"{p.BitrateKbps / 1000.0:F1} Mbps"); }
            var text = string.Join("   ", hudParts);
            // HUD 坐标用「视频窗口像素」，不是流的像素（否则齿轮会被算到窗口外面）
            var hudScale = VideoHost.XamlRoot?.RasterizationScale ?? 1.0;
            var w = Math.Max(200, (int)Math.Round(VideoHost.ActualWidth * hudScale));
            var h = Math.Max(120, (int)Math.Round(VideoHost.ActualHeight * hudScale));
            var hudX = _settings.OverlayPosition is 0 or 3 ? 16.0 : _settings.OverlayPosition is 2 or 5 ? Math.Max(16.0, w - 620) : 16.0;
            var hudY = _settings.OverlayPosition is 3 or 4 or 5 ? Math.Max(16.0, h - 56) : 14.0;
            _video.SetHudAlign(_settings.OverlayPosition switch
            {
                1 or 4 => 1,   // 上中 / 下中
                2 or 5 => 2,   // 右上 / 右下
                _ => 0,        // 左
            });
            _video.SetHudText(text, _settings.OverlayOpacity, hudX, hudY);
            // 齿轮位置只初始化一次；之后由 native 负责拖动吸附和自动隐藏
            if (!_hudGearInitialized)
            {
                _hudGearInitialized = true;
                _video.SetHudGear((int)Math.Max(8, w - 56), 12, true);
            }

            if (_video.TakeHudGearClick())
            {
                ToggleControlPanel();
            }
        }

    }
    // SetThreadExecutionState 的常量（保持屏幕常亮用）
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    /// <summary>标题栏文字（也在任务栏显示）：主机 · 应用 · 分辨率@帧率。</summary>
    private void UpdateTitle()
    {
        Title = $"Moonlight 串流 - {_host} · {_appTitle ?? "Desktop"}  {_settings.Width}×{_settings.Height}@{_settings.Fps}";

        if (TitleText is not null)
        {
            TitleText.Text = Title;
        }

        // 标题栏图标（与主窗口一致）
        try
        {
            var png = System.IO.Path.Combine(AppContext.BaseDirectory, "app.png");
            if (System.IO.File.Exists(png))
            {
                TitleIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(png));
            }
        }
        catch
        {
        }
    }

    /// <summary>窗口 / 全屏切换；全屏时不要自绘标题栏。</summary>
    private bool _fullscreenApplied;

    private void ApplyWindowMode()
    {
        // 纯 Win32 串流窗口模式：全屏交给原生窗口，不要动 WinUI 的 presenter
        if (_useWin32Stream)
        {
            _video?.SetStreamWindowFullscreen(_settings.FullScreen);
            return;
        }

        if (_settings.FullScreen)
        {
            AppTitleBar.Visibility = Visibility.Collapsed;

            if (!_fullscreenApplied)
            {
                _fullscreenApplied = true;

                // 无边框最大化，而不是独占全屏：独占全屏从屏幕顶部往外拖会触发系统"还原窗口"手势
                if (AppWindow.Presenter is OverlappedPresenter op)
                {
                    op.SetBorderAndTitleBar(false, false);
                    op.Maximize();
                }
                else
                {
                    AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                }
            }

            DispatcherQueue.TryEnqueue(FitVideoSurface);
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateChildVideoRect();

                if (ControlPanel.Visibility == Visibility.Visible)
                {
                    PositionControlPanel();
                }
            });
            return;
        }

        AppTitleBar.Visibility = Visibility.Visible;

        if (_fullscreenApplied)
        {
            _fullscreenApplied = false;

            if (AppWindow.Presenter is OverlappedPresenter op2)
            {
                op2.SetBorderAndTitleBar(true, false);
                if (op2.State == OverlappedPresenterState.Maximized)
                {
                    op2.Restore();
                }
            }
            else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            }
        }

        ResizeToWorkArea();
        DispatcherQueue.TryEnqueue(UpdateChildVideoRect);
    }
    private void ResizeToWorkArea()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = area.WorkArea;
        var scale = VideoPanel.XamlRoot?.RasterizationScale ?? 1.0;

        // 视频区按所选分辨率的宽高比开窗；底部状态栏大约 70 DIP，算进客户区
        var aspect = Math.Max(0.5, (double)_settings.Width / _settings.Height);
        var titleHeight = (int)Math.Round(36 * scale);
        var statusHeight = (int)Math.Round(70 * scale);
        var maxVideoWidth = Math.Min(1500, work.Width - 80);
        var maxVideoHeight = work.Height - 80 - statusHeight - titleHeight;
        var videoWidth = Math.Min(maxVideoWidth, (int)Math.Round(maxVideoHeight * aspect));
        var videoHeight = (int)Math.Round(videoWidth / aspect);

        var clientWidth = videoWidth;
        var clientHeight = videoHeight + statusHeight + titleHeight;

        AppWindow.ResizeClient(new SizeInt32(clientWidth, clientHeight));
        AppWindow.Move(new PointInt32(
            work.X + (work.Width - clientWidth) / 2,
            work.Y + (work.Height - clientHeight) / 2));
    }

    // ---------------- 视频面（D3D11 → SwapChainPanel） ----------------

    /// <summary>视频面按流的宽高比等比缩放，居中；多余部分留给窗口背景（不再拉伸变形）。</summary>
    private void FitVideoSurface()
    {
        var areaW = VideoArea.ActualWidth;
        var areaH = VideoArea.ActualHeight;
        if (areaW < 2 || areaH < 2)
        {
            return;
        }

        var streamW = _video?.StreamWidth ?? 0;
        var streamH = _video?.StreamHeight ?? 0;
        if (streamW <= 0 || streamH <= 0)
        {
            streamW = Math.Max(1, _settings.Width);
            streamH = Math.Max(1, _settings.Height);
        }

        var aspect = (double)streamW / streamH;
        double width, height;
        if (areaW / areaH > aspect)
        {
            height = areaH;
            width = areaH * aspect;
        }
        else
        {
            width = areaW;
            height = areaW / aspect;
        }

        VideoHost.Width = Math.Round(width);
        VideoHost.Height = Math.Round(height);

        if (_useChildVideo)
        {
            DispatcherQueue.TryEnqueue(UpdateChildVideoRect);
        }
    }
    private void OnVideoPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width < 2 || e.NewSize.Height < 2)
        {
            return;
        }

        if (_pointerLocked)
        {
            // 面板尺寸变了，夹取矩形得跟着更新，否则指针会跑到画面外
            var rect = PanelScreenRect();
            NativeMouse.ClipCursorTo(ref rect);
            CenterCursor(rect);
            _lastPointerPos = new Windows.Foundation.Point(e.NewSize.Width / 2, e.NewSize.Height / 2);
            _awaitCenter = true;
        }

        var scale = VideoPanel.XamlRoot?.RasterizationScale ?? 1.0;
        var w = (int)(e.NewSize.Width * scale);
        var h = (int)(e.NewSize.Height * scale);

        if (_video is not null)
        {
            _video.Resize(w, h);
            return;
        }

        if (_useChildVideo)
        {
            ChildDiag($"OnVideoPanelSizeChanged(child): video={( _video is not null)} size={e.NewSize.Width:F0}x{e.NewSize.Height:F0}");
            UpdateChildVideoRect();
            return;
        }

        try
        {
            _video = new VideoSurface(VideoPanel, w, h, System.IO.Path.Combine(AppContext.BaseDirectory, "test-1080p60.h264"));

            if (_demo)
            {
                StreamText.Text = "演示流（本地 1080p60）";
            }
            else
            {
                var rc = _video.StartStream(
                    _host, _settings.Width, _settings.Height, _settings.Fps, _settings.BitrateKbps,
                    _appId, _settings.Codec, _settings.HdrMode, _settings.HostPort, _settings.HostCertSha256);
                var codecName = _settings.Codec switch
                {
                    1 => "H.264",
                    2 => "HEVC",
                    3 => "AV1",
                    _ => "自动",
                };
                StreamText.Text = rc == 0
                    ? $"连接 {_host} · {_appTitle ?? "appid " + _appId}（{_settings.Width}×{_settings.Height}@{_settings.Fps}，{_settings.BitrateKbps / 1000.0:F0} Mbps，编码 {codecName}）…"
                    : $"MS_Start 失败：{rc}";
            }
        }
        catch (Exception ex)
        {
            StreamText.Text = "视频面初始化失败：" + ex.Message;
            try
            {
                DiagLog.Write("video-error.log", ex.ToString());
            }
            catch
            {
            }
        }
    }

    /// <summary>在画面正中显示连接/状态文字（并让转圈重新转起来）。</summary>
    private void ShowStatus(string text)
    {
        StreamText.Text = text;
        StatusOverlay.Visibility = Visibility.Visible;
        ConnectRing.IsActive = true;
    }

    private void HideStatus()
    {
        StatusOverlay.Visibility = Visibility.Collapsed;
        ConnectRing.IsActive = false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hinst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x10;
    private const uint WM_SETICON = 0x0080;

    /// <summary>给原生串流窗口设置标题栏/任务栏图标（Win32 模式下 AppWindow.SetIcon 不管用）。</summary>
    private void ApplyStreamWindowIcon()
    {
        try
        {
            if (_video is null || !_useWin32Stream)
            {
                return;
            }

            var hwnd = _video.StreamWindowHandle;
            if (hwnd == IntPtr.Zero)
            {
                ChildDiag("ApplyStreamWindowIcon: hwnd=0");
                return;
            }

            var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (!System.IO.File.Exists(icoPath))
            {
                ChildDiag($"ApplyStreamWindowIcon: missing {icoPath}");
                return;
            }

            var big = LoadImageW(IntPtr.Zero, icoPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
            var small = LoadImageW(IntPtr.Zero, icoPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
            if (big != IntPtr.Zero)
            {
                SendMessageW(hwnd, WM_SETICON, (IntPtr)1, big);   // ICON_BIG
            }
            if (small != IntPtr.Zero)
            {
                SendMessageW(hwnd, WM_SETICON, (IntPtr)0, small); // ICON_SMALL
            }

            ChildDiag($"ApplyStreamWindowIcon: hwnd=0x{hwnd.ToInt64():X} big={(big != IntPtr.Zero)} small={(small != IntPtr.Zero)}");
        }
        catch (Exception ex)
        {
            ChildDiag($"ApplyStreamWindowIcon failed: {ex.Message}");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    /// <summary>
    /// 视频在独立的 Win32 子窗口里渲染，会盖住 XAML 叠加层。
    /// 需要显示遮罩/菜单时先把子窗口藏起来。
    /// </summary>
    private void SetChildVideoVisible(bool visible)
    {
        if (!_useChildVideo)
        {
            return;
        }

        try
        {
            var shown = 0;
            // 视频窗口是主窗口的子窗口，必须先拿到主窗口句柄再往下找
            var mainHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            foreach (var cls in new[] { "MoonlightChildVideoWin32", "MoonlightChildVideo" })
            {
                var hwnd = FindWindowExW(mainHwnd, IntPtr.Zero, cls, null);
                if (hwnd == IntPtr.Zero)
                {
                    continue;
                }

                ShowWindow(hwnd, visible ? SW_SHOW : SW_HIDE);
                shown++;
            }

            ChildDiag($"SetChildVideoVisible({visible}): main=0x{mainHwnd.ToInt64():X} matched={shown}");
        }
        catch (Exception ex)
        {
            ChildDiag($"SetChildVideoVisible failed: {ex.Message}");
        }
    }

    /// <summary>断线重连：整屏遮罩 + 中央显示进度。</summary>
    private void ShowReconnectOverlay(string text, string subText)
    {
        // 重连期间由重连逻辑独占遮罩，阶段轮询先停（否则会把「RTSP 握手」盖回来）
        _stageTimer?.Stop();
        _stageTimer = null;
        _overlayVisible = true;
        ReconnectText.Text = text;
        ReconnectSubText.Text = subText;
        ReconnectRing.IsActive = true;
        ReconnectOverlay.Visibility = Visibility.Visible;

        ChildDiag($"overlay show: {text} / {subText} vis={ReconnectOverlay.Visibility} win32={_useWin32Stream}");

        if (_useWin32Stream)
        {
            // 纯 Win32 串流窗口：用原生 layered 遮罩窗口（SUI_SetStatus），
            // WinUI 窗口保持隐藏，不会多出一个窗口
            var nativeText = string.IsNullOrWhiteSpace(subText) ? text : text + "\n" + subText;
            _video?.SetWindowStatus(nativeText);
            ChildDiag($"overlay show(native): {nativeText}");
            return;
        }

        // XAML 模式：视频子窗口会盖住遮罩，先藏起来
        SetChildVideoVisible(false);
    }

    private void HideReconnectOverlay()
    {
        _overlayVisible = false;
        ReconnectOverlay.Visibility = Visibility.Collapsed;
        ReconnectRing.IsActive = false;

        if (_useWin32Stream)
        {
            _video?.SetWindowStatus(string.Empty);
            ChildDiag("overlay hide(native)");
        }
        else
        {
            SetChildVideoVisible(true);
        }

        ChildDiag("overlay hide: cleared");
    }

    /// <summary>渲染泵心跳：UI 线程 3 秒没跑过 RenderTick 就记一行日志（区分"解码卡"和"UI 线程被卡"）。</summary>
    private void StartRenderHeartbeat()
    {
        var thread = new System.Threading.Thread(() =>
        {
            while (!_closed)
            {
                System.Threading.Thread.Sleep(1000);

                if (_closed || _video is null) { continue; }

                var idle = Environment.TickCount64 - System.Threading.Interlocked.Read(ref _lastRenderTickMs);
                if (idle < 3000 || idle > 600000) { continue; }
                if (Environment.TickCount64 - System.Threading.Interlocked.Read(ref _lastPumpWarnMs) < 5000) { continue; }

                System.Threading.Interlocked.Exchange(ref _lastPumpWarnMs, Environment.TickCount64);
                try
                {
                    DiagLog.Write("render-heartbeat.log",
                        $"!! 渲染泵停摆 {idle} ms（UI 线程被阻塞？）");
                }
                catch { }
            }
        })
        { IsBackground = true, Name = "render-heartbeat" };

        thread.Start();
    }
    private void OnRendering(object? sender, object e)
    {
        _lastCompositionTickMs = Environment.TickCount64;
        RenderTick();
    }

    /// <summary>取一条 native 侧的降级/回退提示并显示（每帧调用，开销只是一次加锁取队列）。</summary>
    private void TryShowNativeNotice()
    {
        try
        {
            if (_video?.PollNotice() is { Length: > 0 } notice)
            {
                ChildDiag($"notice: {notice}");
                _video.SetToast(notice, 4000);
            }
        }
        catch
        {
        }
    }

    private void RenderTick()
    {
        if (_video is null)
        {
            return;
        }

        // 诊断：渲染泵两次 tick 间隔异常（>300ms）说明 DWM/合成器把 UI 线程挤住了
        {
            var nowMs = Environment.TickCount64;
            var gap = nowMs - System.Threading.Interlocked.Read(ref _lastRenderTickMs);
            if (gap > 300 && nowMs - _lastRenderGapWarn > 1000)
            {
                _lastRenderGapWarn = nowMs;
                ChildDiag($"render 间隔 {gap}ms（面板={(_controlWindow is null ? 0 : 1)}）");
            }
        }

        System.Threading.Interlocked.Exchange(ref _lastRenderTickMs, Environment.TickCount64);

        // native 侧的降级/回退事件（硬解回退软解等）每帧取一次：
        // 不能等 streamState>=1，回退发生在视频流建立阶段，短命会话可能还没到 1 就结束。
        TryShowNativeNotice();

        var t0 = _clock.Elapsed.TotalMilliseconds;
        try
        {
            _video.Render();
        }
        catch (Exception ex)
        {
            ChildDiag($"Render 异常：{ex.GetType().Name}: {ex.Message}");
            ShowStatus("渲染失败：" + ex.Message);
            _video = null;
            return;
        }

        var cost = _clock.Elapsed.TotalMilliseconds - t0;
        _videoFrames++;

        var now = _clock.Elapsed.TotalSeconds;
        if (_lastVideoReport < 0 || now - _lastVideoReport >= 1.0)
        {
            var fps = _lastVideoReport < 0 ? 0 : _videoFrames / (now - _lastVideoReport);
            _ = fps;
            _videoFrames = 0;
            _lastVideoReport = now;

            var (streamState, streamStage) = _video.StreamStatus();

            // 流分辨率已知或变了：按新宽高比重新摆放视频面
            var knownW = _video.StreamWidth;
            var knownH = _video.StreamHeight;
            if (knownW > 0 && knownH > 0 && (knownW != _fittedStreamW || knownH != _fittedStreamH))
            {
                _fittedStreamW = knownW;
                _fittedStreamH = knownH;
                FitVideoSurface();
            }

            if (streamState >= 2)
            {
                ApplyRemoteCursorMode();
            }

            // native 侧的降级/回退事件在 TryShowNativeNotice 里每帧取（不能等 state>=1）

            // D3D 设备丢失（0x887A0005）后画面会永久冻结，且重启串流也不会自愈：
            // 提示用户并停止轮询，避免一直黑屏干等
            if (!_deviceLostReported && _video.IsDeviceLost())
            {
                _deviceLostReported = true;
                ChildDiag("D3D 设备丢失，画面无法继续，提示用户重连");
                ShowStatus("显卡设备丢失（可能被驱动重置），请关闭串流后重新进入");
            }

            // 首帧上屏后把中间的「准备中」浮层收掉
            if (StatusOverlay.Visibility == Visibility.Visible &&
                _video.DecodedFrames > 0 &&
                (streamState == 2 || _demo))
            {
                HideStatus();
            }

            if (_pointerLocked && !_pointerLockForced && streamState != 2)
            {
                ExitPointerLock("stream ended");
            }

            if (streamState != 0)
            {
                var (packets, bytes, _) = _video.StreamStats();
                var (rate, channels, played, underruns) = _video.AudioStats();
                var audioText = channels > 0
                    ? $"音频 {rate / 1000.0:F1}k/{channels}ch 已播 {played / (double)Math.Max(1, rate):F1}s 欠载 {underruns}"
                    : "音频未就绪";
                StreamText.Text = $"{streamStage}（{packets} 包 / {bytes / 1048576.0:F1} MB · {audioText}）";
            }

            RunSelfTest();
            RunPointerLockSelfTest();

            // 首帧显示后预创建控制面板（放在 500ms 定时器里，避开用户操作路径）
            if (!_controlPrecreated && _video is not null && _video.DecodedFrames > 0)
            {
                _controlPrecreated = true;
                DispatcherQueue.TryEnqueue(EnsureControlWindow);
            }
        }
    }

    // ---------------- 指针锁定（relative capture） ----------------

    private readonly HashSet<int> _keysDown = new();
    private readonly HashSet<int> _mouseButtonsDown = new();
    private Windows.Foundation.Point _lastPointerPos;
    private bool _pointerTracking;
    private bool _pointerLocked;
    private long _lastCursorDiagTick;   // cursorTick 诊断节流
    private int _cursorHiddenTicks;     // 主机光标连续不可见的拍数（自动锁定防抖）
    private bool _controlPrecreated;    // 控制面板是否已预创建
    private long _lastRenderGapWarn;    // render 间隔诊断节流
    private DispatcherTimer? _pointerTimer;   // 游戏内自动锁定检测（所有窗口模式都要跑）
    private bool _pointerLockForced;
    private int _hideSteps;
    private NativeMouse.POINT _cursorSavePos;
    private bool _awaitCenter;
    private int _lockTestStage;
    private readonly System.Diagnostics.Stopwatch _lockTestClock = new();

    private void VideoPanel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // 点画面先把传输控制浮层收起来（这一下不发给主机）
        if (ControlPanel.Visibility == Visibility.Visible)
        {
            ControlPanel.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        if (_video is null)
        {
            return;
        }

        // WinUI 的键盘事件只发给有焦点的元素：点一下画面顺便把焦点拿过来
        VideoPanel.Focus(FocusState.Pointer);
        VideoPanel.CapturePointer(e.Pointer);

        var point = e.GetCurrentPoint(VideoPanel);
        _lastPointerPos = point.Position;
        _pointerTracking = true;

        if (point.Properties.IsLeftButtonPressed) { SendMouseButton(1, true); }
        if (point.Properties.IsMiddleButtonPressed) { SendMouseButton(2, true); }
        if (point.Properties.IsRightButtonPressed) { SendMouseButton(3, true); }

        // 点画面不再自动锁定：桌面里拖动/选中窗口时点一下画面就被锁进相对模式，
        // 拖动窗口的速度会和绝对坐标不一致（表现就是"时快时慢"）。
        // 需要手动锁定时用 Ctrl+Alt+Shift+L。

        e.Handled = true;
    }

    private void VideoPanel_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_video is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(VideoPanel);
        if (!point.Properties.IsLeftButtonPressed) { SendMouseButton(1, false); }
        if (!point.Properties.IsMiddleButtonPressed) { SendMouseButton(2, false); }
        if (!point.Properties.IsRightButtonPressed) { SendMouseButton(3, false); }

        if (_mouseButtonsDown.Count == 0 && !_pointerLocked)
        {
            _pointerTracking = false;
            VideoPanel.ReleasePointerCapture(e.Pointer);
        }

        e.Handled = true;
    }

    private void VideoPanel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_video is null)
        {
            return;
        }

        var pos = e.GetCurrentPoint(VideoPanel).Position;
        _lastPointerPos = pos;

        if (_pointerLocked)
        {
            HandleLockedPointerMove(pos);
            e.Handled = true;
            return;
        }

        // 绝对模式：没锁定也把指针在画面里的位置直接映射过去。
        // 这样本地光标永远压在主机光标上 —— 从开始菜单/别的窗口回来时一眼就能对上，
        // 不会再出现"要刚好挪到远程光标上才对齐"的情况。
        if (_settings.AbsoluteMouse)
        {
            if (SyncAbsoluteToPoint(pos))
            {
                e.Handled = true;
            }

            return;
        }

        if (!_pointerTracking)
        {
            return;
        }

        var (dxDip, dyDip) = (pos.X - _lastPointerPos.X, pos.Y - _lastPointerPos.Y);
        _lastPointerPos = pos;
        SendPointerDelta(dxDip, dyDip);

        e.Handled = true;
    }

    /// <summary>
    /// 把「面板里的 DIP 坐标」映射成流画面坐标并立刻发绝对位置。
    /// 同时把虚拟光标挪到这个点，这样紧接着锁定指针是从这里继续，不会跳。
    /// </summary>
    private bool SyncAbsoluteToPoint(Windows.Foundation.Point pos)
    {
        var video = _video;
        var w = VideoPanel.ActualWidth;
        var h = VideoPanel.ActualHeight;
        if (video is null || w < 2 || h < 2)
        {
            return false;
        }

        video.RefreshStreamSize();
        var streamW = video.StreamWidth > 0 ? video.StreamWidth : _settings.Width;
        var streamH = video.StreamHeight > 0 ? video.StreamHeight : _settings.Height;

        var x = Math.Clamp((int)Math.Round(pos.X / w * streamW), 0, streamW - 1);
        var y = Math.Clamp((int)Math.Round(pos.Y / h * streamH), 0, streamH - 1);

        _absX = x;
        _absY = y;
        _absW = streamW;
        _absH = streamH;
        _absReady = true;

        var rc = video.SendMousePosition(x, y, streamW, streamH);
        if (_absLogCount < 8)
        {
            _absLogCount++;
            PointerLockLogStatic($"abs(sync) {x},{y} / {streamW}x{streamH} rc={rc}");
        }

        return true;
    }

    /// <summary>拖拽（未锁定）时用：DIP 增量 → 主机像素。</summary>
    private void SendPointerDelta(double dxDip, double dyDip)
    {
        var (dx, dy) = ScaleToHost(dxDip, dyDip);
        SendPointerDeltaHost(dx, dy);
    }

    /// <summary>主机像素增量 → 绝对坐标（默认）或相对事件。</summary>
    private void SendPointerDeltaHost(int dx, int dy)
    {
        var video = _video;
        if (video is null)
        {
            return;
        }

        if (_settings.AbsoluteMouse)
        {
            // 没动就绝对不要发坐标：锁定后本地指针会被钉到画面中心，
            // 这时若因为"零位移"事件发一次绝对位置，主机光标就会瞬间跳到中心。
            if (dx == 0 && dy == 0)
            {
                return;
            }

            // 坐标系必须和 SyncAbsoluteToPoint 用同一套：**流的分辨率**，
            // 不是 VideoWidth（那是交换链尺寸）。用错了会让虚拟光标在每次移动时
            // 被重置到画面中心 —— 表现就是"一回到串流窗口鼠标就归中"。
            video.RefreshStreamSize();
            var w = video.StreamWidth > 0 ? video.StreamWidth : Math.Max(1, _settings.Width);
            var h = video.StreamHeight > 0 ? video.StreamHeight : Math.Max(1, _settings.Height);

            if (!_absReady)
            {
                // 只有第一次（还没同步过位置）才放中心；之后一律沿用当前位置
                _absX = w / 2.0;
                _absY = h / 2.0;
                _absW = w;
                _absH = h;
                _absReady = true;
            }
            else if (_absW != w || _absH != h)
            {
                // 流分辨率变了：按比例缩放原位置，别跳到中心
                _absX = _absX / Math.Max(1, _absW) * w;
                _absY = _absY / Math.Max(1, _absH) * h;
                _absW = w;
                _absH = h;
            }

            _absX = Math.Clamp(_absX + dx, 0, w - 1);
            _absY = Math.Clamp(_absY + dy, 0, h - 1);
            var rc = video.SendMousePosition((int)Math.Round(_absX), (int)Math.Round(_absY), w, h);
            if (_absLogCount < 8)
            {
                _absLogCount++;
                PointerLockLogStatic($"abs {(int)_absX},{(int)_absY} / {w}x{h} rc={rc} d=({dx},{dy})");
            }

            return;
        }

        if (dx != 0 || dy != 0)
        {
            video.SendMouseMove(dx, dy);
        }
    }

    /// <summary>用系统光标当前所在位置同步一次（窗口激活 / 进入锁定前用）。</summary>
    private void SyncAbsoluteToSystemCursor()
    {
        if (_video is null)
        {
            return;
        }

        var rect = PanelScreenRect();
        if (rect.Width < 2 || rect.Height < 2 || !NativeMouse.GetCursorPos(out var p))
        {
            return;
        }

        if (p.X < rect.Left || p.X > rect.Right || p.Y < rect.Top || p.Y > rect.Bottom)
        {
            return; // 指针不在画面里就不动主机光标
        }

        var scale = VideoPanel.XamlRoot?.RasterizationScale ?? 1.0;
        var dipX = (p.X - rect.Left) / scale;
        var dipY = (p.Y - rect.Top) / scale;
        SyncAbsoluteToPoint(new Windows.Foundation.Point(dipX, dipY));
    }

    /// <summary>滚轮：一格 = 1，正数向上（可选反转）。</summary>
    private void VideoPanel_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_video is null)
        {
            return;
        }

        var delta = e.GetCurrentPoint(VideoPanel).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            var clicks = delta / 120;
            if (_settings.ReverseScroll)
            {
                clicks = -clicks;
            }

            _video.SendMouseScroll(clicks);
        }

        e.Handled = true;
    }

    private void VideoPanel_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _pointerTracking = false;
    }

    /// <summary>
    /// 进入相对捕获：藏起系统指针、夹在画面矩形里、钉到中心。
    /// 只有真串流（state=2）才进；演示流没有主机可发，点了只当取焦点。
    /// </summary>
    private bool TryEnterPointerLock(bool force, bool gameAuto = false)
    {
        if (_pointerLocked || _video is null)
        {
            return false;
        }

        // 绝对模式不需要相对捕获：本地指针不动、主机光标按位置直接映射，
        // 也就不存在"归中"和"藏不起来的光标"问题。
        // 但游戏内自动锁定（gameAuto）必须绕过它 —— 游戏要的是相对位移，
        // 绝对模式下玩家转了鼠标视角是不动的（这就是 v1.0.50 的老问题）。
        if (_settings.AbsoluteMouse && !gameAuto)
        {
            return false;
        }

        if (!force && _video.StreamStatus().State != 2)
        {
            return false;
        }

        var rect = PanelScreenRect();
        if (rect.Width < 2 || rect.Height < 2)
        {
            return false;
        }

        // 绝对模式：锁定前先把主机光标对到**本地指针真实位置**（不是上次归中的中心），
        // 这样"点回画面"那一下主机光标就在你点的地方，不会被拉回中心。
        if (_settings.AbsoluteMouse)
        {
            SyncAbsoluteToSystemCursor();
        }

        NativeMouse.GetCursorPos(out _cursorSavePos);
        _pointerLocked = true;
        _pointerLockForced = force;
        _awaitCenter = true;

        var hideCount = NativeMouse.ShowCursor(false);
        // 计数可能被别的程序顶成正数；一直减到负值为止，并记下减了几次，退出时原样加回去
        _hideSteps = 1;
        while (hideCount >= 0 && _hideSteps < 8)
        {
            hideCount = NativeMouse.ShowCursor(false);
            _hideSteps++;
        }

        // WinUI 3 每个元素都会自己 SetCursor，ShowCursor 压不住；
        // 而它的光标走输入系统，WM_SETCURSOR 不会被派发到窗口过程（试过子类化，收不到）。
        // 可行做法：锁定期间用定时器反复 SetCursor(NULL)，把框架设回来的光标再抹掉。

        NativeMouse.ClipCursorTo(ref rect);
        CenterCursor(rect);

        // Win32 串流窗口模式下鼠标事件进的是原生窗口，不在 WinUI 面板上 ——
        // 让 native 把 WM_MOUSEMOVE 翻译成相对位移，否则锁定后仍在发绝对坐标（视角几乎不动）。
        _video?.SetMouseSensitivity(_settings.MouseSensitivity);
        _video?.SetPointerLock(true);

        NativeMouse.GetCursorPos(out var centered);

        _lastCursorPhys = centered;
        _lastPointerPos = new Windows.Foundation.Point(VideoPanel.ActualWidth / 2, VideoPanel.ActualHeight / 2);
        _awaitCenter = true;
        _pointerTracking = true;
        // 指针锁定后不再显示底部提示（那一行已经删掉）

        PointerLockLogStatic(
            $"enter rect=({rect.Left},{rect.Top})-({rect.Right},{rect.Bottom}) " +
            $"panel={VideoPanel.ActualWidth:F0}x{VideoPanel.ActualHeight:F0} " +
            $"saved=({_cursorSavePos.X},{_cursorSavePos.Y}) centered=({centered.X},{centered.Y}) " +
            $"hideCount={hideCount} force={force}");
        return true;
    }

    /// <summary>退出捕获：解夹取、恢复系统指针和原位置、抬起所有按下的键。</summary>
    private void ExitPointerLock(string reason)
    {
        if (!_pointerLocked)
        {
            return;
        }

        _pointerLocked = false;
        _pointerLockForced = false;
        _awaitCenter = false;

        _video?.SetPointerLock(false);
        NativeMouse.ClipCursorFree(IntPtr.Zero);
        var showCount = 0;
        for (var i = 0; i < _hideSteps; i++)
        {
            showCount = NativeMouse.ShowCursor(true);
        }
        _hideSteps = 0;

        NativeMouse.SetCursorPos(_cursorSavePos.X, _cursorSavePos.Y);

        ReleaseAllInput();

        PointerLockLogStatic($"exit ({reason}) showCount={showCount}");
    }

    private void HandleLockedPointerMove(Windows.Foundation.Point pos)
    {
        var w = VideoPanel.ActualWidth;
        var h = VideoPanel.ActualHeight;
        if (w < 2 || h < 2)
        {
            return;
        }

        var rect = PanelScreenRect();
        var pw = Math.Max(1, rect.Right - rect.Left);
        var ph = Math.Max(1, rect.Bottom - rect.Top);

        // 刚做过 SetCursorPos：下一帧的真实位置只当锚点，不算移动
        if (_awaitCenter)
        {
            NativeMouse.GetCursorPos(out _lastCursorPhys);
            _awaitCenter = false;
            return;
        }

        // 增量一律以「系统光标真实位置」为准：WinUI 的 PointerMoved 里可能混着
        // 居中前排队的事件（旧坐标），拿它算 delta 就会把主机光标带偏。
        if (!NativeMouse.GetCursorPos(out var now))
        {
            return;
        }

        var dxPhys = now.X - _lastCursorPhys.X;
        var dyPhys = now.Y - _lastCursorPhys.Y;
        _lastCursorPhys = now;

        // 指针被外部瞬移（SetCursorPos 居中、窗口激活、切 DPI）：这类事件一律丢掉。
        // 正常鼠标两次事件之间跳不了 250 物理像素，拿这个当阈值最稳。
        if (Math.Abs(dxPhys) > 250 || Math.Abs(dyPhys) > 250)
        {
            return;
        }

        SendPointerDeltaPhysical(dxPhys, dyPhys, pw, ph);

        // 贴近边缘就把指针钉回中心：否则增量被窗口边界吃掉，3D 视角转不动
        var margin = (int)Math.Min(60.0 * (VideoPanel.XamlRoot?.RasterizationScale ?? 1.0),
                                   Math.Min(pw, ph) * 0.2);
        if (now.X < rect.Left + margin || now.X > rect.Right - margin ||
            now.Y < rect.Top + margin || now.Y > rect.Bottom - margin)
        {
            CenterCursor(rect);
            NativeMouse.GetCursorPos(out _lastCursorPhys);
            _awaitCenter = true;
        }
    }

    /// <summary>面板坐标（DIP）→ 主机像素：乘"视频分辨率 / 面板尺寸"。</summary>
    private (int Dx, int Dy) ScaleToHost(double dx, double dy)
    {
        var video = _video;
        if (video is null || VideoPanel.ActualWidth <= 0 || VideoPanel.ActualHeight <= 0)
        {
            return ((int)Math.Round(dx), (int)Math.Round(dy));
        }

        video.RefreshStreamSize();
        var streamW = video.StreamWidth > 0 ? video.StreamWidth : _settings.Width;
        var streamH = video.StreamHeight > 0 ? video.StreamHeight : _settings.Height;

        // 面板尺寸是 DIP，流是像素：先换到物理像素再比
        var scale = VideoPanel.XamlRoot?.RasterizationScale ?? 1.0;
        var sx = streamW / (VideoPanel.ActualWidth * scale);
        var sy = streamH / (VideoPanel.ActualHeight * scale);

        return ((int)Math.Round(dx * sx), (int)Math.Round(dy * sy));
    }

    /// <summary>物理像素增量 → 主机像素（流分辨率 / 面板物理尺寸）。</summary>
    private void SendPointerDeltaPhysical(int dxPhys, int dyPhys, int panelWidthPhys, int panelHeightPhys)
    {
        var video = _video;
        if (video is null)
        {
            return;
        }

        video.RefreshStreamSize();
        var streamW = video.StreamWidth > 0 ? video.StreamWidth : _settings.Width;
        var streamH = video.StreamHeight > 0 ? video.StreamHeight : _settings.Height;

        var sx = streamW / (double)Math.Max(1, panelWidthPhys);
        var sy = streamH / (double)Math.Max(1, panelHeightPhys);

        SendPointerDeltaHost((int)Math.Round(dxPhys * sx), (int)Math.Round(dyPhys * sy));
    }

    /// <summary>
    /// 面板在屏幕上的物理像素矩形：WinUI 坐标是 DIP，SetCursorPos/ClipCursor 收的是物理像素，
    /// 所以要 乘 RasterizationScale → ClientToScreen。
    /// </summary>
    private NativeMouse.RECT PanelScreenRect()
    {
        var transform = VideoPanel.TransformToVisual(null);
        var topLeft = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
        var bottomRight = transform.TransformPoint(new Windows.Foundation.Point(VideoPanel.ActualWidth, VideoPanel.ActualHeight));
        var scale = VideoPanel.XamlRoot?.RasterizationScale ?? 1.0;

        var p1 = new NativeMouse.POINT { X = (int)Math.Round(topLeft.X * scale), Y = (int)Math.Round(topLeft.Y * scale) };
        var p2 = new NativeMouse.POINT { X = (int)Math.Round(bottomRight.X * scale), Y = (int)Math.Round(bottomRight.Y * scale) };

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        NativeMouse.ClientToScreen(hwnd, ref p1);
        NativeMouse.ClientToScreen(hwnd, ref p2);

        return new NativeMouse.RECT { Left = p1.X, Top = p1.Y, Right = p2.X, Bottom = p2.Y };
    }

    private static bool CenterCursor(NativeMouse.RECT rect)
    {
        var ok = NativeMouse.SetCursorPos((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
        if (!ok)
        {
            PointerLockLogStatic($"center failed err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }

        return ok;
    }

    private static void PointerLockLogStatic(string message)
    {
        AppendLog("pointer-lock.log", message);
    }

    /// <summary>追加一行带时间戳的日志（统一走 DiagLog：%LOCALAPPDATA% → TEMP → 程序目录）。</summary>
    private static void AppendLog(string fileName, string message)
    {
        DiagLog.Write(fileName, message);
    }

    private void VideoPanel_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_video is null || e.Key == Windows.System.VirtualKey.None)
        {
            return;
        }

        // Ctrl+Alt+Shift+Q 释放指针（和 Moonlight 的默认快捷键一致）；其余按键照常发给主机
        if (_pointerLocked &&
            e.Key == Windows.System.VirtualKey.Q &&
            NativeMouse.IsKeyDown(NativeMouse.VkControl) &&
            NativeMouse.IsKeyDown(NativeMouse.VkMenu) &&
            NativeMouse.IsKeyDown(NativeMouse.VkShift))
        {
            ExitPointerLock("hotkey");
            e.Handled = true;
            return;
        }

        // Ctrl+Alt+Shift+L 手动锁定（窗口化游戏：主机光标可见，自动判定不会锁）
        if (!_pointerLocked &&
            e.Key == Windows.System.VirtualKey.L &&
            NativeMouse.IsKeyDown(NativeMouse.VkControl) &&
            NativeMouse.IsKeyDown(NativeMouse.VkMenu) &&
            NativeMouse.IsKeyDown(NativeMouse.VkShift))
        {
            TryEnterPointerLock(force: true, gameAuto: true);
            e.Handled = true;
            return;
        }

        var vk = (int)e.Key;
        if (_keysDown.Add(vk))
        {
            _video.SendKey(vk, true);
        }

        e.Handled = true;
    }

    private void VideoPanel_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_video is null)
        {
            return;
        }

        var vk = (int)e.Key;
        _keysDown.Remove(vk);
        _video.SendKey(vk, false);

        e.Handled = true;
    }

    // 焦点一走就把指针解锁、把按下的键/键鼠都抬起来，别让主机那边卡键
    private void VideoPanel_LostFocus(object sender, RoutedEventArgs e)
    {
        ExitPointerLock("lost focus");
    }

    private void SendMouseButton(int button, bool down)
    {
        if (_video is null)
        {
            return;
        }

        // Qt: swapmousebuttons —— 左右键互换（按下/抬起都换，状态集合里记的是换过之后的键）
        if (_settings.SwapMouseButtons)
        {
            button = button switch
            {
                1 => 3,
                3 => 1,
                _ => button,
            };
        }

        if (down ? !_mouseButtonsDown.Add(button) : !_mouseButtonsDown.Remove(button))
        {
            return;
        }

        _video.SendMouseButton(button, down);
    }

    private void ReleaseAllInput()
    {
        if (_video is null)
        {
            return;
        }

        foreach (var vk in _keysDown)
        {
            _video.SendKey(vk, false);
        }
        _keysDown.Clear();

        foreach (var button in _mouseButtonsDown.ToArray())
        {
            _video.SendMouseButton(button, false);
        }
        _mouseButtonsDown.Clear();

        _pointerTracking = false;
    }

    // ---------------- 自测（无头验证） ----------------

    private readonly System.Diagnostics.Stopwatch _streamClock = new();
    private int _selfTestStep;

    private void RunSelfTest()
    {
        if (_video is null || Environment.GetEnvironmentVariable("ML_SELFTEST") != "1")
        {
            return;
        }

        var (state, _) = _video.StreamStatus();
        if (state != 2)
        {
            _selfTestStep = 0;
            _streamClock.Reset();
            return;
        }

        if (_selfTestStep == 0)
        {
            _streamClock.Restart();
            _selfTestStep = 1;
            SelfTestLog("streaming，开始计时");
        }

        var t = _streamClock.Elapsed.TotalSeconds;

        if (_selfTestStep == 1 && t >= 2.0)
        {
            // 相对移动没法指定绝对位置：先往左上顶一大截（系统会把指针夹在 (0,0)），
            // 再走 (300,200)，这样主机上的落点就是可预期的，方便截图验证。
            var clamp = _video.SendMouseMove(-3000, -3000);
            var move = _video.SendMouseMove(300, 200);
            var rightDown = _video.SendMouseButton(3, true);
            var rightUp = _video.SendMouseButton(3, false);
            SelfTestLog($"t={t:F1}s clamp={clamp} move={move} rightDown={rightDown} rightUp={rightUp}");
            _selfTestStep = 2;
        }
        else if (_selfTestStep == 2 && t >= 5.0)
        {
            var escDown = _video.SendKey(0x1B, true);   // ESC
            var escUp = _video.SendKey(0x1B, false);
            SelfTestLog($"t={t:F1}s escDown={escDown} escUp={escUp}");
            _selfTestStep = 3;
        }
    }

    private static void SelfTestLog(string line)
    {
        AppendLog("input-selftest.log", line);
    }

    /// <summary>ML_LOCKTEST=1：演示流下也进锁两秒，验证藏指针/夹取/钉中心/恢复这一串。</summary>
    private void RunPointerLockSelfTest()
    {
        if (Environment.GetEnvironmentVariable("ML_LOCKTEST") != "1" || _video is null)
        {
            return;
        }

        switch (_lockTestStage)
        {
            case 0 when _video.VideoWidth > 0:
                _lockTestStage = 1;
                _lockTestClock.Restart();
                break;
            case 1 when _lockTestClock.Elapsed.TotalSeconds >= 2.0:
                _lockTestStage = 2;
                _lockTestClock.Restart();
                PointerLockLogStatic($"selftest enter={TryEnterPointerLock(force: true)}");
                break;
            case 2 when _lockTestClock.Elapsed.TotalSeconds >= 2.0:
                ExitPointerLock("selftest");
                _lockTestStage = 3;
                break;
        }
    }
}
