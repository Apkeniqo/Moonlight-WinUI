using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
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

    internal int HostPort => _settings.HostPort;

    public string? AppTitle => _appTitle;

    public bool QuitAfterStream => _settings.QuitAfterStream;

    /// <summary>true = 本会话使用预设快照：临时调整只在内存生效，不写回全局 settings.json，也不跟随全局串流参数。</summary>
    internal bool UsesPreset { get; }

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private int _videoFrames;
    private double _lastVideoReport = -1;
    private bool _isActive = true;

    public StreamWindow(string host, bool demo, StreamSettings settings, int appId = 1, string? appTitle = null, bool usesPreset = false)
    {
        InitializeComponent();
        _labels.Apply(Content);
        _labels.Status(StreamText, ControlStatusText, ReconnectText, ReconnectSubText);
        _labels.Watch(ControlFullScreenButton, ContentControl.ContentProperty);
        LocalizeControlHeaders();
        Closed += (_, _) => _labels.Clear();

        ChildDiag($"ctor: useChildVideo={_useChildVideo}");

        _host = host;
        _demo = demo;
        _settings = settings.Clone();
        StreamSettings.Saved += OnSettingsSaved;
        _appId = appId;
        _appTitle = appTitle;
        UsesPreset = usesPreset;

        // 演示流不启用手柄：清掉上一会话可能留在原生层的手动虚拟手柄类型偏好
        if (_demo)
        {
            ClearGamepadLaunchPreference("demo");
        }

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
        // 原生窗口事件和首帧检测始终运行，不依赖性能浮窗。
        _windowPollTimer.Tick += WindowPollTimer_Tick;
        _windowPollTimer.Start();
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
            CancelPendingFileOfferPublish();
            _chunkDispatcher.ClearPending();
            _clipboardPollPolicy.Reset();
            HostFileOffer.ClearPublishedOffers();
            try
            {
                Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged -= OnClipboardContentChanged;
                Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged -= Clipboard_ContentChanged;
            }
            catch
            {
            }
            ExitPointerLock("window closed");
            _perfTimer.Stop();
            _perfTimer.Tick -= PerfTimer_Tick;
            _windowPollTimer.Stop();
            _idrTimer?.Stop();
            CancelResolutionVerification();
            WindowSubclass.Uninstall();
            NativeKeyboardHook.ShouldSwallowKey = null;
            NativeKeyboardHook.Uninstall();
            ReleaseAllInput();   // 统一抬起本会话已转发的输入（含钩子转发的 Win 键）；只清已按集合，不动其它状态。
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
            // 退出释放：复用 SuspendGamepadForStop（停表、解绑、Suspend 停震/清键），再 Dispose；
            // 之后 CleanupNativeAsync 在后台 StopStream 时不会再有 Tick 并发进入手柄层。
            SuspendGamepadForStop();
            if (_gamepad is not null)
            {
                try { _gamepad.Dispose(); }
                catch (Exception ex) { ChildDiag($"gamepad: Dispose 异常：{ex.GetType().Name} {ex.Message}"); }
                _gamepad = null;
                ChildDiag("gamepad: 已释放（退出串流）");
            }
            var closingVideo = _video;
            _video = null;
            SetThreadExecutionState(EsContinuous);   // 解除防休眠

            // 控制面板是隐藏窗口（SafeClose 里 AppWindow.Hide），不显式关掉的话
            // WinUI 认为还有活窗口 —— 关主窗口后进程会赖在后台，只能去任务管理器结束。
            try { _controlWindow?.Close(); } catch { }
            _controlWindow = null;

            if (closingVideo is not null)
            {
                NativeCleanup = CleanupNativeAsync(closingVideo);

            }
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
    private bool _packetsGrew;            // 本次采样包数是否真的增长（排除 StartStream 清零）
    private bool _gotPacketsThisSession;  // 本轮会话是否收到过视频包（首帧前不能判停滞，否则会无限重连）
    private long _sessionStartTick;       // 本轮 StartStream 成功时刻（首帧宽限从这算）
    private int _healthyTicks;            // 连续健康采样数（恢复要稳定 2 拍）
    private long _lastWatchDiagTick;      // 看门狗诊断日志节流
    private bool _overlayVisible;         // 遮罩当前是否显示（单一真相源）
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _overlayHideTimer;   // 「已重新连接」提示的隐藏定时器（可取消）
    private const int StallMs = 1500;     // 多久没有新包就判定断线（不等 MLC 的 TCP 超时）
    private bool _gaveUpReconnect;
    private const int MaxReconnectAttempts = 5;
    private const int HostProbeTimeoutMs = 1500;    // 主动探测：TCP 连接超时（超时=网络失联证据）
    private const int StallProbeIntervalMs = 5000;   // 视频包停滞时的静默探测冷却：避免每拍都查主机
    private bool _unknownProbeRunning;    // 未分类中断/停滞的主机状态探测进行中（同一时刻只允许一个）
    private int _unknownProbeToken;       // 探测/关闭代次：关闭或新会话开始后作废在途探测结果
    private int _streamEpoch;             // 会话生命周期代次：首连/重启/重连/终态关闭时递增
    private bool _terminalCloseIssued;    // 终态关闭（含重试耗尽）已发起：防多条异步路径重复 Close/重入
    private long _lastStallProbeTick;     // 上次停滞探测时刻（限频）

    private DispatcherTimer? _panelFollowTimer;   // 面板打开期间跟随串流窗口移动
    private RectInt32 _panelAnchor;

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
    /// <summary>原生窗口实时居中；只在菜单显示期间检查尺寸和跨屏 DPI 变化。</summary>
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
        try { _video?.SetFollowWindow(IntPtr.Zero); } catch { }
        if (_panelFollowTimer is null)
        {
            return;
        }

        _panelFollowTimer.Stop();
        _panelFollowTimer.Tick -= PanelFollowTick;
    }

    private void PanelFollowTick(object? sender, object e) => RepositionPanelNow();   // 兜底（正常由 native 回调实时触发）

    private bool TryGetPanelBounds(out RectInt32 bounds)
    {
        bounds = default;
        var hwnd = _video?.StreamWindowHandle ?? IntPtr.Zero;
        var origin = default(NativeMouse.POINT);
        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var r) ||
            r.Right < 80 || r.Bottom < 80 || !ClientToScreen(hwnd, ref origin)) { return false; }
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi == 0 ? VideoHost.XamlRoot?.RasterizationScale ?? 1.0 : dpi / 96.0;
        var width = Math.Clamp(r.Right - 40, (int)Math.Round(270 * scale), (int)Math.Round(620 * scale));
        var height = Math.Clamp(r.Bottom - 40, (int)Math.Round(230 * scale), (int)Math.Round(420 * scale));
        bounds = new RectInt32(origin.X + (r.Right - width) / 2, origin.Y + (r.Bottom - height) / 2, width, height);
        return true;
    }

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
            if (_panelFollowTimer?.IsEnabled != true || !TryGetPanelBounds(out var bounds) ||
                bounds.Equals(_panelAnchor)) { return; }
            _controlWindow.Reposition(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            _panelAnchor = bounds;
        }
        catch
        {
            // 跟随失败无所谓，下一拍再试
        }
    }

    private void ShowFluentPanel()
    {
        if (_closed || _endingRemoteApp || !TryGetPanelBounds(out var bounds)) { return; }
        _resumeAfterPanel = _childVideoCreated && (_pointerLocked || _inGameMenu);
        ExitPointerLock("control panel", gameMenu: _resumeAfterPanel);
        EnsureControlWindow();
        if (_controlWindow is not { } panel ||
            !panel.ShowAt(bounds.X, bounds.Y, bounds.Width, bounds.Height, _pendingBitrate)) { return; }
        _panelAnchor = bounds;
        try { _video?.SetFollowWindow(panel.PanelHwnd); } catch (EntryPointNotFoundException) { }
        StartPanelFollow();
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
        _controlWindow.SetPendingResolution(_pendingResolution);
        _controlWindow.QuitStreamAndExit = () => _ = EndRemoteAppAndCloseAsync();
        _controlWindow.BeforeClose = StopPanelFollow;
        _controlWindow.Closed += (_, _) =>
        {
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

        _controlWindow?.ShowAt(x, y, menuW, menuH, _pendingBitrate);
    }

    private bool _endingRemoteApp;
    private async Task EndRemoteAppAndCloseAsync()
    {
        if (_closed || _endingRemoteApp) { return; }
        _endingRemoteApp = true;
        _connWatch?.Stop();  // /cancel 会主动断流，不能触发自动重连。
        InvalidateBitrateRequests();
        var port = _settings.HostPort - 5;
        try
        {
            var ok = await Task.Run(() => HostApi.CancelRunningApp(_host, port));
            ChildDiag($"退出并结束串流：cancel={ok}");
        }
        catch (Exception ex) { ChildDiag($"结束远程应用失败：{ex.Message}"); }
        finally
        {
            if (!_closed) { try { Close(); } catch (Exception ex) { ChildDiag($"关窗失败：{ex.Message}"); } }
        }
    }

    private int? _pendingBitrate;
    private int _bitrateGeneration;

    private void InvalidateBitrateRequests()
    {
        _bitrateGeneration++;
        _pendingBitrate = null;
    }

    // Foundation Sunshine 按 launch/resume 时的 clientname 查会话，不是配对设备名。
    // 必须和 native/mlsession.cpp 中两个请求的 clientname 保持一致。
    private const string StreamClientName = "MoonlightWinUI";

    private static string? ChangeBitrateOnHost(string host, int port, int kbps)
    {
        try
        {
            var ok = NativeTls.TryGet(host, port,
                $"/bitrate?bitrate={kbps}&clientname={StreamClientName}",
                CredStore.CrtPath, CredStore.KeyPath, out var body, out var error);
            if (!ok) { return string.IsNullOrWhiteSpace(error) ? "主机无响应" : error; }
            var root = System.Xml.Linq.XElement.Parse(body);
            var code = root.Attribute("status_code")?.Value;
            var reason = root.Attribute("status_message")?.Value ?? string.Empty;
            if (code == "200")
            {
                if (root.Element("bitrate")?.Value.Trim() == "0") { return "主机拒绝切换码率"; }
                if (int.TryParse(root.Attribute("bitrate")?.Value, out var accepted) && accepted != kbps)
                {
                    return $"主机返回的码率不匹配（{accepted} Kbps）";
                }
                return null;
            }
            return code switch
            {
                "404" when reason.Contains("session", StringComparison.OrdinalIgnoreCase) => "找不到当前串流会话（404）",
                "400" when reason.Contains("800000") => "主机热切换上限为 800 Mbps（400）",
                "404" => "主机未提供码率接口或会话已结束（404）",
                _ => $"主机拒绝请求（{code ?? "无状态码"}）"
            };
        }
        catch (System.Xml.XmlException) { return "主机未返回有效的码率响应"; }
        catch (Exception ex) { return ex.Message; }
    }

    // 同一会话只发一个在途请求。连续应用时合并中间值，允许切回原码率。
    private async Task ApplyBitrateAsync(int target)
    {
        var busy = _pendingBitrate.HasValue;
        _pendingBitrate = target;
        _controlWindow?.ShowBitrateStatus($"正在请求 {target / 1000.0:F0} Mbps…");
        if (busy) { return; }
        var generation = _bitrateGeneration;
        var port = _settings.HostPort - 5;
        while (_pendingBitrate is int kbps)
        {
            var error = await Task.Run(() => ChangeBitrateOnHost(_host, port, kbps));
            if (_closed || generation != _bitrateGeneration) { return; }
            ChildDiag($"bitrate: client={StreamClientName} port={port} want={kbps} result={error ?? "ok"}");
            if (error is null)
            {
                _settings.BitrateKbps = kbps;
                SaveSessionSettings();
            }
            if (_pendingBitrate != kbps) { continue; }
            _pendingBitrate = null;
            var message = error is null ? $"主机已接受 {kbps / 1000.0:F0} Mbps" : $"改码率失败：{error}";
            _controlWindow?.ShowBitrateStatus(message);
            StreamText.Text = ControlStatusText.Text = message;
            _video?.SetToast(message, 2500);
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
        SaveSessionSettings();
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
    internal void ApplyStreamSettings((int Width, int Height)? resolution, int bitrate, bool? fullScreen = null)
    {
        // 没有显式选择分辨率时，不因实际尺寸变化而发送分辨率请求。
        ApplyStreamSettings(resolution?.Width ?? _settings.Width, resolution?.Height ?? _settings.Height,
            bitrate, fullScreen ?? _settings.FullScreen, resolution.HasValue);
    }

    internal void ApplyStreamSettings(int wantWidth, int wantHeight, int wantBitrate, bool wantFullScreen) =>
        ApplyStreamSettings(wantWidth, wantHeight, wantBitrate, wantFullScreen, true);

    private void ApplyStreamSettings(int wantWidth, int wantHeight, int wantBitrate, bool wantFullScreen, bool applyResolution)
    {
        if (_closed || _endingRemoteApp || _reconnecting || _restarting)
        {
            return;
        }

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
        // 分辨率比较实际流尺寸；码率比较在途目标或本会话最后确认值。
        _video?.RefreshStreamSize();
        var curW = _video?.StreamWidth ?? 0;
        var curH = _video?.StreamHeight ?? 0;
        var resolutionChanged = applyResolution && (_pendingResolution is { } pending
            ? pending != (wantWidth, wantHeight)
            : _video is not null && (curW > 0 && curH > 0
                ? wantWidth != curW || wantHeight != curH
                : wantWidth != _settings.Width || wantHeight != _settings.Height));
        ChildDiag($"resolution: apply want={wantWidth}x{wantHeight} actual={curW}x{curH} changed={resolutionChanged}");
        var bitrateChanged = wantBitrate != (_pendingBitrate ?? _settings.BitrateKbps);
        var fullScreenChanged = wantFullScreen != _settings.FullScreen;

        if (fullScreenChanged)
        {
            _settings.FullScreen = wantFullScreen;
            SaveSessionSettings();
            ApplyWindowMode();
        }

        // 1) 码率：即时生效，不重连
        if (bitrateChanged)
        {
            _ = ApplyBitrateAsync(wantBitrate);
        }

        // 2) 分辨率只走控制流热切换，不支持时保持当前串流，不回退到重连。
        if (resolutionChanged && _video is { } video)
        {
            var rc = video.RequestResolution(wantWidth, wantHeight);
            if (rc != 0)
            {
                ChildDiag($"resolution: control-stream rc={rc}, 保留当前串流");
                var message = "无法热切换分辨率，当前串流保持不变";
                _controlWindow?.ShowResolutionStatus(message);
                ControlStatusText.Text = message;
                video.SetToast(message, 3500);
                return;
            }

            if (video.GetVideoInfo().Codec == 4)
            {
                video.SetPyrowaveTargetSize(wantWidth, wantHeight);
            }

            // 快速切回原尺寸也要发新请求，不能把仍在播放的旧尺寸当作新请求已生效。
            var alreadyAtTarget = curW == wantWidth && curH == wantHeight;
            _pendingResolution = (wantWidth, wantHeight);
            _controlWindow?.SetPendingResolution(_pendingResolution);
            _resolutionSwitchUntil = Environment.TickCount64 + ResolutionSwitchTimeoutMs;
            ChildDiag($"resolution: control-stream ok {wantWidth}x{wantHeight}");
            _ = VerifyResolutionAppliedAsync(video, wantWidth, wantHeight, alreadyAtTarget);
        }
        else if (!bitrateChanged && !fullScreenChanged)
        {
            ControlStatusText.Text = _pendingResolution.HasValue || _pendingBitrate.HasValue ? "正在应用…" : "设置已保存";
        }
    }

    private const int ResolutionSwitchTimeoutMs = 12000;
    private int _resolutionVerifySeq;
    private (int Width, int Height)? _pendingResolution;
    private long _resolutionSwitchUntil;

    private void CancelResolutionVerification()
    {
        _resolutionVerifySeq++;
        _pendingResolution = null;
        _resolutionSwitchUntil = 0;
        if (!_closed) { _controlWindow?.SetPendingResolution(null); }
    }

    private async Task VerifyResolutionAppliedAsync(VideoSurface video, int wantWidth, int wantHeight, bool alreadyAtTarget)
    {
        var seq = ++_resolutionVerifySeq;
        var deadline = _resolutionSwitchUntil;
        var lastDecodedFrames = video.DecodedFrames;
        var lastFrameTick = 0L;
        do
        {
            await Task.Delay(100);
            if (_closed || seq != _resolutionVerifySeq || !ReferenceEquals(_video, video))
            {
                return;
            }

            video.RefreshStreamSize();
            var now = Environment.TickCount64;
            if (video.DecodedFrames > lastDecodedFrames)
            {
                lastFrameTick = now;
            }
            lastDecodedFrames = video.DecodedFrames;
            var matches = video.StreamWidth == wantWidth && video.StreamHeight == wantHeight;
            // 协议没有应用结果回执。切回原尺寸时，等中间尺寸出现，或在窗口结束时检验最终画面。
            if (!matches)
            {
                alreadyAtTarget = false;
            }
            else if (lastFrameTick != 0 && now - lastFrameTick < StallMs && (!alreadyAtTarget || now >= deadline))
            {
                _settings.Width = wantWidth;
                _settings.Height = wantHeight;
                CancelResolutionVerification();
                SaveSessionSettings();
                UpdateTitle();
                video.SetVideoAspect(wantWidth, wantHeight);
                _controlWindow?.ShowResolutionStatus($"已切换至 {wantWidth} × {wantHeight}");
                ChildDiag($"resolution: applied {wantWidth}x{wantHeight}");
                return;
            }
        } while (Environment.TickCount64 < deadline);

        CancelResolutionVerification();
        if (video.GetVideoInfo().Codec == 4)
        {
            video.SetPyrowaveTargetSize(0, 0);
        }
        ChildDiag($"resolution: NOT applied want={wantWidth}x{wantHeight} actual={video.StreamWidth}x{video.StreamHeight}");
        var message = "未确认主机已应用新分辨率，保持当前串流";
        _controlWindow?.ShowResolutionStatus(message);
        ControlStatusText.Text = message;
        video.SetToast(message, 3500);
    }

    private bool _restarting;
    private Task? _nativeSessionOperation;
    internal Task NativeCleanup { get; private set; } = Task.CompletedTask;
    internal bool IsClosing => _closed;
    private readonly LanguageBindings _labels = new();

    // 原生启动等待提示的原文（null 表示当前不是启动等待：重连遮罩、首帧后或已清空）。
    private string? _nativeWaitRaw;
    private bool _nativeWaitFromStage;
    private bool _nativeWaitHdrHint;
    // 备用 WinUI 路径正在显示的启动阶段原文（切语言时据此重绘）。
    private string? _xamlWaitStage;
    private const string HdrRetryHint = "（如已启用 HDR，可在设置中关闭 HDR 后重试）";

    private void LocalizeControlHeaders()
    {
        ControlResolution.Header = Locale.T("分辨率");
        ControlBitrate.Header = Locale.T("码率（Mbps）");
    }

    private string RenderNativeWaitStatus()
    {
        if (_nativeWaitRaw is null) return string.Empty;
        var text = _nativeWaitFromStage ? StreamTextLocalizer.Stage(_nativeWaitRaw) : Locale.T(_nativeWaitRaw);
        return _nativeWaitHdrHint ? text + Locale.T(HdrRetryHint) : text;
    }

    /// <summary>备用 WinUI 路径的阶段行：只翻译阶段与诊断片段，包数/字节/音频数值原样保留。</summary>
    private void ShowXamlStageLine(string rawStage)
    {
        if (_video is not { } video) return;
        var (packets, bytes, _) = video.StreamStats();
        var (rate, channels, played, underruns) = video.AudioStats();
        var audioText = channels > 0
            ? Locale.T($"音频 {rate / 1000.0:F1}k/{channels}ch 已播 {played / (double)Math.Max(1, rate):F1}s 欠载 {underruns}")
            : Locale.T("音频未就绪");
        StreamText.Text = $"{StreamTextLocalizer.Stage(rawStage)}（{packets} 包 / {bytes / 1048576.0:F1} MB · {audioText}）";
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SendTitleTimeout(IntPtr hwnd, uint msg, IntPtr wParam, string title, uint flags, uint timeout, out IntPtr result);

    internal void RefreshLanguage()
    {
        if (_closed) return;
        _labels.Refresh();
        LocalizeControlHeaders();
        _controlWindow?.RefreshLanguage();
        if (_useWin32Stream && _overlayVisible && ReconnectRing.IsActive)
        {
            var overlayText = string.IsNullOrWhiteSpace(ReconnectSubText.Text) ? ReconnectText.Text : ReconnectText.Text + "\n" + ReconnectSubText.Text;
            _video?.SetWindowStatus(overlayText);
        }
        else if (_useWin32Stream && !_overlayVisible && !_reconnecting && !_restarting && !_firstFrameShown && _nativeWaitRaw is not null)
        {
            _video?.SetWindowStatus(RenderNativeWaitStatus());
        }
        else if (!_useWin32Stream && !_overlayVisible && !_reconnecting && !_restarting && !_firstFrameShown &&
                 StatusOverlay.Visibility == Visibility.Visible && _xamlWaitStage is not null)
        {
            ShowXamlStageLine(_xamlWaitStage);
        }
        UpdateTitle();
        var hwnd = _video?.StreamWindowHandle ?? IntPtr.Zero;
        if (hwnd != IntPtr.Zero)
            SendTitleTimeout(hwnd, 0x000C /* WM_SETTEXT */, IntPtr.Zero, $"{App.ProductName} {Locale.T("串流")} - {_host}", 2, 100, out _);
    }

    private async Task CleanupNativeAsync(VideoSurface video)
    {
        if (_nativeSessionOperation is { } operation)
        {
            try { await operation; }
            catch (Exception ex) { ChildDiag($"close: 会话操作失败：{ex.Message}"); }
        }

        try
        {
            await Task.Run(video.StopStream);
            // HWND 由 UI 线程创建，也必须在这里销毁。
            video.DisposeAfterStop();
        }
        catch (Exception ex)
        {
            ChildDiag($"close: 串流清理失败：{ex.Message}");
        }
    }

    private async Task StopBeforeRestartAsync(VideoSurface video)
    {
        // 重连 / 参数重启：后台 StopStream 之前先在 UI 线程停表并 Suspend，直到下一次 Prepare 才恢复 Tick
        ExitPointerLock("stream restart");
        _cursorModeApplied = false;
        SuspendGamepadForStop();
        var stop = Task.Run(video.StopStream);
        _nativeSessionOperation = stop;
        if (await Task.WhenAny(stop, Task.Delay(5000)) != stop)
        {
            ChildDiag("reconnect: StopStream 超过 5s 未返回，继续等待旧会话退出");
        }
        await stop;
    }

    /// <summary>
    /// 致命的输出/渲染失败统一出口：只提示一次，置 _closed 后走现有 Close/Closed 清理流程；
    /// 同时停掉看门狗/超时/阶段计时并作废在途探测与重连，绝不启动、重连或重试。
    /// </summary>
    private void CloseForFatal(string source, string title, string message, string detail)
    {
        if (_closed || _terminalCloseIssued || _endingRemoteApp)
        {
            return;
        }

        _terminalCloseIssued = true;
        _streamEpoch++;
        _unknownProbeToken++;
        _connWatch?.Stop();
        _connectTimeoutTimer?.Stop();
        _stageTimer?.Stop();
        _idrTimer?.Stop();
        if (_overlayVisible)
        {
            HideReconnectOverlay();
        }
        else
        {
            ReconnectRing.IsActive = false;
        }

        ChildDiag($"fatal: 安全结束串流（不自动重连/不重启） source={source} detail={detail} " +
                  $"attempts={_reconnectAttempts} reconnecting={_reconnecting} restarting={_restarting}");
        _closed = true;   // 先置位：同步/异步续体、看门狗、重启和重连路径立即退出，避免任何重新起流
        try
        {
            _video?.ShowWindowError(title, message);
        }
        catch (Exception ex)
        {
            ChildDiag($"fatal: 错误提示失败：{ex.Message}");
        }

        try { Close(); } catch (Exception ex) { ChildDiag($"fatal: 关窗异常 {ex.Message}"); }
    }

    /// <summary>运行中 D3D 设备丢失（含 Win32 顶层窗口路径）：看门狗早期与渲染入口共用，只提示/关窗一次，不自动重连。</summary>
    private bool CheckDeviceLostAndAbort(VideoSurface video)
    {
        if (_deviceLostReported)
        {
            return true;
        }

        if (_closed || _terminalCloseIssued)
        {
            return true;
        }

        bool lost;
        try { lost = video.IsDeviceLost(); }
        catch { lost = false; }
        if (!lost)
        {
            return false;
        }

        _deviceLostReported = true;
        ChildDiag("D3D 设备丢失，画面无法继续，提示用户关闭后重新进入（不自动重连/不重启）");
        CloseForFatal("device-lost", "显卡设备丢失",
            "显卡设备丢失（可能被驱动重置），本次串流已结束，请关闭后重新进入。",
            "ML_IsDeviceLost=1");
        return true;
    }

    /// <summary>
    /// 在 UI 线程准备本次会话的 HDR 输出：只降级本次会话的实际模式，从不写持久偏好 _settings.HdrMode。
    /// 0=成功（可能降级 SDR）；1=成功降级 SDR；负数/其它值=失败，复用 CloseForFatal 安全关窗且不启动/重试。
    /// preferredHdrMode：首连/手动重启传持久偏好 _settings.HdrMode；自动重连传原会话实际模式 _sessionHdrMode。
    /// </summary>
    private HdrStartDecision PrepareHdrForStart(VideoSurface video, int preferredHdrMode)
    {
        var preferred = HdrSessionPolicy.NormalizePreference(preferredHdrMode);
        var canRequestHdr = HdrSessionPolicy.CanRequestHdr(_useChildVideo, _useWin32Stream, _settings.Codec);
        var requestHdr = canRequestHdr && preferred != HdrSessionPolicy.SdrMode;

        var result = video.SetHdrOutput(requestHdr);
        bool? actual = null;
        if (requestHdr && result == 0)
        {
            actual = video.GetHdrOutputEnabled();
        }

        var decision = HdrSessionPolicy.DecideAfterOutputSet(preferred, requestHdr, result, actual);
        int? reconcileResult = null;
        if (decision.Action == HdrStartAction.ReconcileSdr)
        {
            ChildDiag($"HDR：SetHdrOutput(1) 返回 0，但实际输出未启用 HDR（ML_GetHdrOutput=0），本地收口为 SDR（pref={preferred}，持久偏好不变）");
            reconcileResult = video.SetHdrOutput(false);
            decision = HdrSessionPolicy.DecideAfterSdrReconcile(preferred, reconcileResult.Value);
        }

        if (decision.Action == HdrStartAction.CloseWithoutStart)
        {
            ChildDiag($"HDR：输出准备失败 rc={result} reconcileRc={(reconcileResult.HasValue ? reconcileResult.Value.ToString() : "n/a")} " +
                      $"pref={preferred} requestHdr={requestHdr} child={_useChildVideo} win32={_useWin32Stream} codec={_settings.Codec} " +
                      $"reason={decision.Reason}，安全关窗，不启动/不重试");
            CloseForFatal("hdr-output-init", "显卡输出初始化失败",
                "无法启用或切换显卡输出，本次串流未启动。请检查显卡驱动、显示器 HDR 设置，或关闭 HDR 后重试。",
                $"requestHdr={requestHdr} rc={result} reconcileRc={(reconcileResult.HasValue ? reconcileResult.Value.ToString() : "n/a")} reason={decision.Reason}");
            return decision;
        }

        _sessionHdrMode = decision.EffectiveHdrMode;   // 只更新本会话实际模式；持久偏好 _settings.HdrMode 保持不变
        var actualText = actual.HasValue ? (actual.Value ? "1" : "0") : "unknown";
        ChildDiag($"HDR：本次会话实际模式={_sessionHdrMode}（pref={preferred} requestHdr={requestHdr} rc={result} actual={actualText} " +
                  $"reconcileRc={(reconcileResult.HasValue ? reconcileResult.Value.ToString() : "n/a")} reason={decision.Reason}，持久偏好不变）");

        if (decision.NotifySdrFallback && preferred != HdrSessionPolicy.SdrMode)
        {
            var message = canRequestHdr
                ? "当前显示输出无法启用 HDR，本次串流使用 SDR（HDR 偏好已保留）"
                : "当前编码或窗口模式仅支持 SDR，本次使用 SDR（HDR 偏好已保留）";
            try { video.SetToast(message, 4000); } catch { }
        }
        return decision;
    }

    /// <summary>Win32 串流窗口创建前预选要创建的交换链格式；负返回/未知返回必须安全关窗，不继续建窗/起流。</summary>
    private bool PreselectHdrForStreamWindow(VideoSurface video)
    {
        var preferred = HdrSessionPolicy.NormalizePreference(_settings.HdrMode);
        var canRequestHdr = HdrSessionPolicy.CanRequestHdr(_useChildVideo, _useWin32Stream, _settings.Codec);
        var requestHdr = canRequestHdr && preferred != HdrSessionPolicy.SdrMode;
        var result = video.SetHdrOutput(requestHdr);
        if (HdrSessionPolicy.ClassifyOutputResult(result) == HdrOutputCallResult.Failed)
        {
            ChildDiag($"HDR：建窗前 SetHdrOutput({(requestHdr ? 1 : 0)}) 返回 {result}（pref={preferred}），安全关窗，不创建/不启动/不重试");
            CloseForFatal("hdr-output-preselect", "显卡输出初始化失败",
                "无法初始化显卡输出，本次串流未启动。请检查显卡驱动、显示器 HDR 设置，或关闭 HDR 后重试。",
                $"requestHdr={requestHdr} rc={result}");
            return false;
        }

        ChildDiag($"HDR：建窗前预选输出 requestHdr={requestHdr} rc={result}（pref={preferred}）");
        return true;
    }

    private async Task<int> StartAfterStopAsync(VideoSurface video, bool reconnect = false)
    {
        // 自动重连只恢复原会话的实际 HDR 模式（不能用可能刚变的持久偏好另起协商）；
        // 首连/手动参数重启按持久偏好重新核对实际输出，仍只在本地降级本次会话。
        var preferredHdrMode = reconnect ? _sessionHdrMode : _settings.HdrMode;
        var hdr = PrepareHdrForStart(video, preferredHdrMode);
        if (hdr.Action == HdrStartAction.CloseWithoutStart)
        {
            return HdrPrepareAbortedRc;   // CloseForFatal 已安全关窗；不再调用任何原生启动/重试
        }

        var settings = _settings.Clone();
        // 重连 / 按新参数重启同样是真实 StartStream：旧会话已 Stop 完毕，在 UI 线程重新 Prepare 并下发启动位图。
        // （调用点都在 UI 线程：RestartStreamCoreAsync / BeginReconnectAsync，await 后回到 UI 同步上下文）
        // 自动重连只能用 StartReconnectStream（原生 MS_StartReconnect：仅 /resume 原应用，绝不 /launch）；
        // 首连和手动改参数重启仍走正常的 StartStream（保留 /launch↔/resume 原逻辑）。
        PrepareGamepadForStart();
        var sessionHdrMode = hdr.EffectiveHdrMode;
        var start = Task.Run(() => reconnect
            ? video.StartReconnectStream(
                _host, settings.Width, settings.Height, settings.Fps, settings.BitrateKbps,
                _appId, settings.Codec, sessionHdrMode, settings.HostPort, settings.HostCertSha256)
            : video.StartStream(
                _host, settings.Width, settings.Height, settings.Fps, settings.BitrateKbps,
                _appId, settings.Codec, sessionHdrMode, settings.HostPort, settings.HostCertSha256));
        _nativeSessionOperation = start;
        return await start;
    }

    private bool _deviceLostReported;
    private int _sessionHdrMode;      // 本会话/本次重连实际使用的 HDR 模式（0=SDR 1=HDR10 2=HLG），与持久偏好 _settings.HdrMode 分离
    private const int HdrPrepareAbortedRc = -2000;   // PrepareHdrForStart 致命失败：未调用 native 起流

    private async System.Threading.Tasks.Task RestartStreamAsync()
    {
        if (_closed || _demo || _video is not { } video)
        {
            return;
        }

        if (_restarting || _reconnecting)
        {
            ChildDiag("restart: 已在重连中，忽略重复请求");
            return;
        }

        _restarting = true;
        _streamEpoch++;              // 作废在途的 Unknown 探测结果：这是手动重启，不是自动重连
        _unknownProbeToken++;
        InvalidateBitrateRequests();
        try
        {
            CancelResolutionVerification();
            await RestartStreamCoreAsync(video);
        }
        catch (Exception ex)
        {
            ChildDiag($"restart: 异常 {ex.Message}");
        }
        finally
        {
            _restarting = false;
        }
    }

    private async Task RestartStreamCoreAsync(VideoSurface video)
    {
        ShowStatus("正在按新参数重连…");
        await StopBeforeRestartAsync(video);
        await Task.Delay(400);
        if (_closed)
        {
            return;
        }

        var rc = await StartAfterStopAsync(video);
        if (_closed)
        {
            return;
        }

        // 重连会把主机侧的光标模式重置成默认值（视频内合成），必须重新申请一次本地光标，
        // 否则画面里会重新出现"远程光标"
        _cursorModeApplied = false;
        _cursorModeAttempts = 0;
        _appliedCursorShape = -1;

        if (rc == 0)
        {
            _sessionStartTick = Environment.TickCount64;
            if (!_firstFrameShown) { StartStagePolling(); }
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
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out WinRect rect);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private bool _firstFrameShown;
    private bool _lostBeforeFirstFrame;
    private bool _handshakeComplete;
    private GamepadInput? _gamepad;
    private GamepadMode _gamepadModeForStream = GamepadMode.Auto;   // 首次构造快照：整次串流（含重连/重启）固定用这一档
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _gamepadTimer;   // UI 线程约 8ms 驱动手柄输入
    private bool _gamepadInitDone;      // 只尝试初始化一次（失败或开关全关后不再重试）
    private bool _gamepadPrepared;      // 本轮 StartStream 已 Prepare 且未 Suspend：只有此时 Tick 才被允许
    private long _lastGamepadErrorLogTick;   // 手柄层异常日志节流（避免每 8ms 刷屏）
    private DispatcherTimer? _perfCardTimer;   // 已停用：性能卡片改由 WinUI PerfOverlay 承载
    private bool _closed;   // StreamWindow 已关闭：所有定时器回调必须提前退出
    private DispatcherTimer? _renderWatchdog;   // Rendering 停摆时的兜底驱动
    private long _lastCompositionTickMs;        // 只由 CompositionTarget.Rendering 更新
    private long _lastRenderTickMs;             // RenderTick 心跳（跨线程用 Interlocked）
    private long _lastPumpWarnMs;               // 渲染泵停摆日志节流
    private DispatcherTimer? _clipboardTimer;        // 轮询主机剪贴板
    private readonly ClipboardPollPolicy _clipboardPollPolicy = new();
    private readonly ClipboardChunkDispatcher _chunkDispatcher = new(HostFileOffer.HandleChunkRequest);
    private bool _clipboardPollBusy;
    private bool _hasSelfClipboardSequence;
    private uint _selfClipboardSequence;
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

    private bool _inGameMenu;
    private bool _resumeAfterPanel;

    private void SetGameMenuTracking(bool enabled)
    {
        _inGameMenu = enabled;
        // 首次判定仍按 250ms 去抖。已经确认是相对输入的会话快速响应游戏 UI 切换。
        if (_pointerTimer is not null)
            _pointerTimer.Interval = TimeSpan.FromMilliseconds(enabled || _pointerLocked ? 32 : 250);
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

        if (_childVideoCreated)
        {
            var command = _video.TakePointerCommand();
            if (command != 0) SetSessionCaptureMode(command == 1 ? 2 : command == 2 ? 1 : 0);
            if (_pointerLocked && !_video.PointerLocked) ExitPointerLock("native released");
        }
        var mode = _captureOverride ?? _settings.PointerCaptureMode;
        if (mode == 2 || !CanCapturePointer())
        {
            if (mode == 2 || _closed || _restarting || _reconnecting || _overlayVisible)
                _resumeAfterPanel = false;
            if (!_resumeAfterPanel || _pointerLocked) ExitPointerLock("disabled, suspended or not foreground");
            return;
        }
        if (_resumeAfterPanel)
        {
            _resumeAfterPanel = false;
            SetGameMenuTracking(true);
            _video.EnterGameMenu();
        }
        if (mode == 1)
        {
            if (!_pointerLocked && _video.GetMouseButtons() == 0) TryEnterPointerLock(true, true);
            return;
        }
        if (!_cursorModeApplied) return;

        // 暂停菜单已由一次成功的自动捕获确认。恢复时只等光标隐藏和按键松开，
        // 不再走初次进入的三拍判断；切换间隙的绝对移动由原生窗口拦截。
        if (_inGameMenu)
        {
            if (!state.Visible && _video.GetMouseButtons() == 0)
            {
                if (TryEnterPointerLock(force: false, gameAuto: true))
                {
                    ChildDiag("pointer: resumed raw input from game menu");
                }
                else ExitPointerLock("menu resume unavailable");
            }
            return;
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
            ExitPointerLock("host cursor visible（桌面/UI）", gameMenu: _childVideoCreated);
        }
    }

    private bool OnStreamKeyHook(int vk, bool isDown)
    {
        if (vk != NativeKeyboardHook.VkLeftWin && vk != NativeKeyboardHook.VkRightWin)
        {
            return false;
        }

        if (isDown)
        {
            // 只有真正的串流前台才接管 Win 键。Win32 串流时前台是原生 SUI 顶层窗口，
            // WinUI 的 Activated/_isActive 不可靠：后台必须放行，不能吞本机 Win 键。
            if (_video is null || !IsStreamForeground())
            {
                return false;
            }
            if (_keysDown.Add(vk))
            {
                _video.SendKey(vk, true);
            }
            return true;
        }

        // 抬起只释放本会话确实转发且仍按下的键；失焦后才到的抬起也要补发，避免主机卡 Win。
        if (_video is not null && _keysDown.Remove(vk))
        {
            _video.SendKey(vk, false);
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

        // 即使主机不推送光标形状，仍允许手动切换相对输入。
        StartPointerAutoLock();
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
    /// <summary>保存本会话的串流参数；预设会话只在内存生效，不写回全局 settings.json。</summary>
    private void SaveSessionSettings()
    {
        if (!UsesPreset)
        {
            _settings.Save();
        }
    }

    /// <summary>设置保存后实时跟随：材质、日志等全局项；预设会话不覆盖自身串流参数。</summary>
    private void OnSettingsSaved(StreamSettings saved)
    {
        if (_closed)
        {
            return;
        }

        // 全局项（不属于预设快照的串流参数）：主界面卡片行数、诊断日志。预设会话也要跟随。
        _settings.AppCardRows = saved.AppCardRows;
        _settings.LogDir = saved.LogDir;
        if (_settings.EnableLogging != saved.EnableLogging)
        {
            _settings.EnableLogging = saved.EnableLogging;
            try
            {
                _video?.SetLoggingEnabled(saved.EnableLogging);
            }
            catch
            {
            }
        }

        if (!UsesPreset)
        {
            // 主窗口刚切的手柄开关 / 虚拟手柄类型要同步进本窗口的设置快照，否则本窗口随后因改码率/分辨率/全屏保存时
            // 会用旧值覆盖掉主窗口的改动。统一开关写入时同步两个兼容字段，旧配置仍可迁移。
            // 已创建的 GamepadInput 实例与本会话快照不重建，本次串流不受影响。
            _settings.GamepadEnabled = saved.GamepadEnabled;
            _settings.DualSenseAsXboxMode = saved.DualSenseAsXboxMode;
            _settings.VirtualGamepadMode = saved.VirtualGamepadMode;
            // HdrMode 是持久偏好而非本会话实际模式：同步主窗口刚保存的偏好，避免本窗口随后保存
            // 码率/全屏/分辨率等其它设置时把旧偏好写回磁盘；不改变 _sessionHdrMode 或当前原生输出。
            _settings.HdrMode = saved.HdrMode;
            if (_settings.PointerCaptureMode != saved.PointerCaptureMode)
            {
                _settings.PointerCaptureMode = saved.PointerCaptureMode;
                _captureOverride = null;
                ExitPointerLock("capture setting changed");
            }
            _settings.MouseSensitivity = saved.MouseSensitivity;
            if (_childVideoCreated && _pointerLocked) _video?.SetMouseSensitivity(saved.MouseSensitivity);
            var swapChanged = _settings.SwapMouseButtons != saved.SwapMouseButtons;
            var reverseChanged = _settings.ReverseScroll != saved.ReverseScroll;
            if (swapChanged)
            {
                // 原生切换会重映射当前按键；先抬旧映射按住的左右键，中键不互换。
                SendMouseButton(1, false);
                SendMouseButton(3, false);
            }
            if (reverseChanged)
            {
                _wheelRemainder = 0;
                _wheelHRemainder = 0;
            }
            _settings.SwapMouseButtons = saved.SwapMouseButtons;
            _settings.ReverseScroll = saved.ReverseScroll;
            if (swapChanged || reverseChanged)
            {
                ApplyMouseOptions();
            }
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
        if (_closed || _demo || _video is null || _endingRemoteApp || _terminalCloseIssued)
        {
            return;
        }

        var video = _video;

        // 看门狗是 Win32 顶层窗口路径也会经过的共享入口：设备丢失优先于终态探测/宽限期/
        // 首帧前保护/重连与重启中的守卫，发现即只提示一次并安全关窗，绝不自动重连或重启。
        if (CheckDeviceLostAndAbort(video))
        {
            return;
        }

        // 先读原生会话结束分类（独立于 MS_Status 的 Phase/stage）：
        // 主机正常终止/主机错误/仅 resume 的终态失败优先级最高——哪怕正在宽限期、首帧前、
        // 被 stalled 判为无包、或正在自动重连/手动重启中，也立即关窗不重试。
        var end = video.GetEndInfo();
        if (StreamReconnectPolicy.TryGetTerminalClose(end.Kind, out var terminalDecision))
        {
            CloseForTerminal(terminalDecision, end, "watch-terminal");
            return;
        }

        if (_reconnecting || _restarting || _gaveUpReconnect)
        {
            return;
        }

        // StartStream 只是启动线程，native 侧握手还要几秒：宽限期不由这里提前返回，
        // 而是交给纯逻辑判定（恢复判定不受宽限期阻挡）。
        bool connected;
        bool stalled;
        try
        {
            var (packets, _, isConnected) = video.StreamStats();
            connected = isConnected;

            // 断网时 MLC 要等 TCP 超时（约 10 秒）才报断开，先用「包数停滞」快速判定
            var nowTick = Environment.TickCount64;
            // 每拍重新比较：不能沿用上一拍的“有新包”，归零也不代表收到包。
            _packetsGrew = packets > _lastPackets;
            _lastPackets = packets;
            if (_packetsGrew)
            {
                _lastPacketsTick = nowTick;
                _gotPacketsThisSession = true;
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

        // 重连后正在等首帧时 native 仍在建立：读取原生状态供纯判定使用。
        int nativeState = 0;
        try
        {
            nativeState = video.StreamStatus().State;
        }
        catch
        {
        }

        var now = Environment.TickCount64;
        var input = new ReconnectWatchInputs
        {
            Closed = _closed,
            Demo = _demo,
            EndingRemoteApp = _endingRemoteApp,
            Reconnecting = _reconnecting,
            Restarting = _restarting,
            GaveUp = _gaveUpReconnect,
            EndKind = end.Kind,
            HostNotified = end.HostNotified,
            Connected = connected,
            Stalled = stalled,
            PacketsGrew = _packetsGrew,
            GotPacketsThisSession = _gotPacketsThisSession,
            DecodedFrames = video.DecodedFrames,
            NativeState = nativeState,
            InGrace = now < _reconnectGraceUntil,
            WasConnected = _wasConnected,
            FirstFrameShown = _firstFrameShown,
            LostBeforeFirstFrame = _lostBeforeFirstFrame,
            ResolutionSwitchPending = now < _resolutionSwitchUntil,
            SessionAgeMs = _sessionStartTick > 0 ? now - _sessionStartTick : -1,
            Attempts = _reconnectAttempts,
            MaxAttempts = MaxReconnectAttempts,
            HealthyTicks = _healthyTicks,
        };

        var decision = StreamReconnectPolicy.Decide(in input);

        switch (decision)
        {
            case ReconnectDecision.Healthy:
                _wasConnected = true;
                _lastStallProbeTick = 0;
                return;

            case ReconnectDecision.ReconnectHealthyTick:
                _healthyTicks++;
                return;

            case ReconnectDecision.ReconnectRecovered:
                _healthyTicks++;
                if (_overlayVisible)
                {
                    ChildDiag($"reconnect: 已恢复连接（连续 {_healthyTicks} 拍健康）");

                    // 恢复时直接收遮罩 + 轻提示，不再用整屏遮罩换文案（那会闪）
                    HideReconnectOverlay();
                    HideStatus();
                    ReconnectRing.IsActive = false;
                    try { video.SetToast("已重新连接", 2000); } catch { }

                    // 重连后主机可能迟迟不发 IDR（HEVC 下表现就是一片绿/黑），主动催几次
                    StartIdrRecovery();
                }

                _wasConnected = true;
                _reconnectAttempts = 0;
                _reconnectGraceUntil = 0;
                _healthyTicks = 0;
                _lastStallProbeTick = 0;
                return;

            case ReconnectDecision.ProbeUnknown:
                _healthyTicks = 0;
                if (!_unknownProbeRunning)
                {
                    _ = ResolveUnclassifiedDisconnectAsync(false, end.Kind, end.ErrorCode, end.HostNotified);
                }
                return;

            case ReconnectDecision.ProbeStall:
                _healthyTicks = 0;
                // 单独的 1.5s 无新包不算断线（静止画面/主机暂停发送都可能）：静默探测主机状态，
                // 限制探测频率，探测期间包恢复直接作废旧结果。绝不直接重连或关窗。
                if (!_unknownProbeRunning && now - _lastStallProbeTick >= StallProbeIntervalMs)
                {
                    _lastStallProbeTick = now;
                    _ = ResolveUnclassifiedDisconnectAsync(true, end.Kind, end.ErrorCode, end.HostNotified);
                }
                return;

            case ReconnectDecision.BeginReconnect:
                _healthyTicks = 0;
                ChildDiag($"reconnect: 判定断线（网络中断，仅 resume） kind={end.Kind} error={end.ErrorCode} " +
                          $"hostNotified={end.HostNotified} connected={connected} stalled={stalled} " +
                          $"lastPkt={_lastPackets} 静默={(now - _lastPacketsTick)}ms state={nativeState} " +
                          $"decoded={video.DecodedFrames} first={_firstFrameShown} beforeFirst={_lostBeforeFirstFrame}");
                await BeginReconnectAsync($"watch:{end.Kind}");
                return;

            case ReconnectDecision.GiveUp:
                _healthyTicks = 0;
                ChildDiag($"reconnect: 判定断线（重试额度已用完） kind={end.Kind} error={end.ErrorCode} " +
                          $"connected={connected} stalled={stalled} attempts={_reconnectAttempts} state={nativeState}");
                await GiveUpReconnectAsync();
                return;

            default:
                _healthyTicks = 0;
                // 诊断：画面没恢复时每 2 秒打一行状态（定位遮罩卡住）
                if (_reconnectAttempts > 0 && now - _lastWatchDiagTick > 2000)
                {
                    _lastWatchDiagTick = now;
                    var healthy = connected && _gotPacketsThisSession && !stalled && video.DecodedFrames > 0;
                    ChildDiag($"watch: connected={connected} stalled={stalled} " +
                              $"gotPkt={_gotPacketsThisSession} pkt={_lastPackets} grew={_packetsGrew} " +
                              $"静默={(now - _lastPacketsTick)}ms attempts={_reconnectAttempts} " +
                              $"healthy={healthy} state={nativeState} kind={end.Kind}");
                }
                return;
        }
    }

    /// <summary>
    /// 终态关闭统一入口（主机正常终止/主机错误/重连时无原游戏/明确拒绝/服务停止/Unknown 但主机可达）：
    /// 不重试；先隐藏重连遮罩、停止看门狗，再置 _closed 后 Close()，重复/并发调用只生效一次。
    /// </summary>
    private void CloseForTerminal(
        ReconnectDecision decision,
        (StreamEndKind Kind, int ErrorCode, bool HostNotified) end,
        string source)
    {
        if (_closed || _endingRemoteApp || _terminalCloseIssued)
        {
            return;
        }

        _terminalCloseIssued = true;
        _streamEpoch++;
        _unknownProbeToken++;      // 作废正在等待或刚返回的主机探测结果
        _connWatch?.Stop();
        if (_overlayVisible)
        {
            HideReconnectOverlay();
        }
        else
        {
            ReconnectRing.IsActive = false;
        }

        ChildDiag($"reconnect: 立即结束串流（不自动重试） source={source} decision={decision} " +
                  $"kind={end.Kind} error={end.ErrorCode} hostNotified={end.HostNotified} " +
                  $"attempts={_reconnectAttempts} reconnecting={_reconnecting} restarting={_restarting} " +
                  $"overlay={_overlayVisible}");
        _closed = true;   // 先置位：同步/异步重入的看门狗、重连或重启续体立即退出
        try { Close(); } catch (Exception ex) { ChildDiag($"close: 关窗异常 {ex.Message}"); }
    }

    /// <summary>自动重连重试额度耗尽：关窗并弹一次错误提示（原逻辑保留）。</summary>
    private async Task GiveUpReconnectAsync()
    {
        if (_closed || _endingRemoteApp || _gaveUpReconnect || _terminalCloseIssued)
        {
            return;
        }

        _terminalCloseIssued = true;
        _gaveUpReconnect = true;
        _streamEpoch++;
        _unknownProbeToken++;
        _connWatch?.Stop();
        ChildDiag("reconnect: 超出次数，结束串流");

        var host = _host;
        var message = $"与 {host} 的连接已中断，自动重连 {MaxReconnectAttempts} 次仍未成功，串流已结束。\n"
                    + "请检查主机是否退出 Sunshine、网络是否可达，然后重新连接。";

        HideReconnectOverlay();
        _closed = true;
        try { Close(); } catch (Exception ex) { ChildDiag($"close: 关窗异常 {ex.Message}"); }
        var main = MainWindow.Instance;
        if (main is not null)
        {
            await main.ShowErrorAsync("串流连接中断", message);
        }
    }

    /// <summary>
    /// 开始一次自动重连（必须走 resume-only 的 StartReconnectStream）。调用方已确认是网络原因；
    /// 进入时先再读一次原生终态（终止/无游戏/拒绝/服务停止优先于重连），所有 await 之后都检查
    /// _closed/_terminalCloseIssued，避免关闭后续体重入拉起或重复 Start。
    /// </summary>
    private async Task BeginReconnectAsync(string reason)
    {
        if (_closed || _terminalCloseIssued || _demo || _endingRemoteApp || _reconnecting || _restarting ||
            _gaveUpReconnect || _video is not { } video)
        {
            return;
        }

        _reconnecting = true;
        _streamEpoch++;              // 作废在途的 Unknown 探测结果
        _unknownProbeToken++;
        InvalidateBitrateRequests();
        try
        {
            // 真正 Stop/Start 之前再确认一次原生终态：终止/无游戏/拒绝/服务停止优先于重连。
            var endBefore = video.GetEndInfo();
            if (StreamReconnectPolicy.TryGetTerminalClose(endBefore.Kind, out var terminalBefore))
            {
                CloseForTerminal(terminalBefore, endBefore, $"before-reconnect:{reason}");
                return;
            }

            // 等第 5 次尝试也失败才退出，不能在它启动前就扣完额度。
            if (_reconnectAttempts >= MaxReconnectAttempts)
            {
                await GiveUpReconnectAsync();
                return;
            }

            _lostBeforeFirstFrame = false;
            _connectTimeoutTimer?.Stop();
            _wasConnected = false;   // 重连期间不接受"断线"判定，等宽限期过或真正连上
            _idrTimer?.Stop();
            _gotPacketsThisSession = false;
            _lastPacketsTick = 0;
            _healthyTicks = 0;

            CancelResolutionVerification();
            _sessionStartTick = 0;
            _reconnectAttempts++;
            ChildDiag($"reconnect: 第 {_reconnectAttempts} 次尝试 reason={reason}");
            // 只用整屏遮罩提示，别再叠一个 StatusOverlay 小卡片
            ShowReconnectOverlay(
                _firstFrameShown ? $"连接中断，正在重新连接…（{_reconnectAttempts}/{MaxReconnectAttempts}）"
                                 : $"首帧前连接中断，正在重试…（{_reconnectAttempts}/{MaxReconnectAttempts}）",
                string.Empty);

            await StopBeforeRestartAsync(video);
            if (_closed || _terminalCloseIssued || _endingRemoteApp)
            {
                return;
            }

            // 旧会话已退出，只给主机侧留一点收尾时间。
            await Task.Delay(150);
            if (_closed || _terminalCloseIssued || _endingRemoteApp)
            {
                return;
            }

            _lastPackets = 0;  // MS_Start 会清零；首个有效样本必须和零比较。
            // 自动重连只能用 StartReconnectStream（原生 MS_StartReconnect：仅 /resume 原应用，绝不 /launch）。
            var rc = await StartAfterStopAsync(video, reconnect: true);
            if (_closed || _terminalCloseIssued || _endingRemoteApp)
            {
                return;
            }

            ChildDiag($"reconnect: StartReconnectStream rc={rc}");
            if (rc == 0)
            {
                _sessionStartTick = Environment.TickCount64;
                _reconnectGraceUntil = _sessionStartTick + 3000;   // 建连宽限期（只防误判断线，恢复不等它）
            }
            else
            {
                // native 还在收尾（g_busy / MS_Init 返回 -1）或上一轮终态不允许重连：退避再看下一拍。
                ChildDiag($"reconnect: StartReconnectStream rc={rc}，退避 2s 后继续");
                await System.Threading.Tasks.Task.Delay(2000);
                if (_closed || _terminalCloseIssued || _endingRemoteApp)
                {
                    return;
                }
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

    /// <summary>
    /// 未分类中断的统一主动探测（不枚举本机网卡，VPN/隧道也适用）：
    ///  - stalledContext=false：原生 Unknown（-1 等，连接已被终止），主机可达一律保守关窗，只有超时/不可达才重试；
    ///  - stalledContext=true：仅 1.5s 视频包停滞（可能只是静止画面），先静默探测主机；TCP 拒绝/明确无应用/明确拒绝 → 关窗，
    ///    仍连且原应用在运行 → 继续等 MLC 终止或明确网络错误（限频再探测），真超时/不可达 → 有限重试。
    /// 探测返回后重新校验关闭/取消/代次/探测期间包是否增长（有增长丢弃旧结果）/最新终态。
    /// </summary>
    private async Task ResolveUnclassifiedDisconnectAsync(bool stalledContext, StreamEndKind endKind, int endError, bool endHostNotified)
    {
        if (_closed || _terminalCloseIssued || _endingRemoteApp || _unknownProbeRunning ||
            _reconnecting || _restarting || _gaveUpReconnect)
        {
            return;
        }

        _unknownProbeRunning = true;
        var token = ++_unknownProbeToken;
        var epoch = _streamEpoch;
        var packetsAtStart = ReadPacketCount();
        var overlayOwned = false;
        var mode = stalledContext ? "stall" : "unknown";
        try
        {
            if (stalledContext)
            {
                // 静止画面/主机暂停发送也可能超过 1.5s 无新包：静默探测，不覆盖画面，不直接重连或关窗。
                ChildDiag($"reconnect: 视频包停滞（尚无原生终止分类） 静默={Environment.TickCount64 - _lastPacketsTick}ms " +
                          $"kind={endKind} error={endError}，静默探测主机状态（间隔={StallProbeIntervalMs}ms，timeout={HostProbeTimeoutMs}ms）");
            }
            else
            {
                ChildDiag($"reconnect: 未分类中断 kind={endKind} error={endError} hostNotified={endHostNotified} " +
                          $"主动探测主机状态（timeout={HostProbeTimeoutMs}ms）");
                ShowReconnectOverlay("正在确认连接状态…", string.Empty);
                overlayOwned = true;
            }

            var probe = await ProbeHostForReconnectAsync();

            // 异步返回后重新检查：取消/关闭/代次变化/已进入重连或重启 → 丢弃过期结果。
            if (_closed || _terminalCloseIssued || _endingRemoteApp || token != _unknownProbeToken ||
                epoch != _streamEpoch || _reconnecting || _restarting || _gaveUpReconnect)
            {
                ChildDiag($"reconnect: 探测结果已过期丢弃 mode={mode} probe={probe} token={token}->{_unknownProbeToken} epoch={epoch}->{_streamEpoch}");
                return;
            }

            // 探测期间视频包只要有过增长就说明旧结果已过时：丢弃，不重连也不关窗（画面可能已恢复）。
            if (HasReceivedPacketsSince(packetsAtStart))
            {
                ChildDiag($"reconnect: 探测期间视频包有增长，丢弃旧结果 mode={mode} probe={probe} " +
                          $"packetsAtStart={packetsAtStart} now={ReadPacketCount()}");
                return;
            }

            (StreamEndKind Kind, int ErrorCode, bool HostNotified) nowEnd =
                _video?.GetEndInfo() ?? (StreamEndKind.None, 0, false);
            if (StreamReconnectPolicy.TryGetTerminalClose(nowEnd.Kind, out var nowTerminal))
            {
                // 首连的非网络初始失败（证书/身份/服务等）：保持原启动错误提示与超时关闭，不静默关窗。
                if (nowEnd.Kind is not (StreamEndKind.AppExit or StreamEndKind.HostError) &&
                    _reconnectAttempts == 0 && !_wasConnected && !_firstFrameShown)
                {
                    return;
                }

                overlayOwned = false;
                CloseForTerminal(nowTerminal, nowEnd, $"probe-recheck:{mode}");
                return;
            }

            if (nowEnd.Kind == StreamEndKind.Graceful)
            {
                return;
            }

            ReconnectDecision decision;
            if (nowEnd.Kind == StreamEndKind.NetworkError)
            {
                // 探测期间原生已给出明确网络分类：按明确网络中断处理。
                decision = _reconnectAttempts >= MaxReconnectAttempts ? ReconnectDecision.GiveUp : ReconnectDecision.BeginReconnect;
            }
            else if (nowEnd.Kind == StreamEndKind.Unknown && StreamReconnectPolicy.IsVideoTrafficTimeout(nowEnd.ErrorCode))
            {
                // -100/-101（无视频流量/完整帧超时）原生归 Unknown：不直接重试也不直接关，
                // 探测证实原应用仍在运行才走 resume-only 有限重试。
                decision = StreamReconnectPolicy.ResolveVideoTimeoutProbe(probe, _reconnectAttempts, MaxReconnectAttempts);
            }
            else if (nowEnd.Kind == StreamEndKind.Unknown || (!stalledContext && nowEnd.Kind == StreamEndKind.None))
            {
                decision = StreamReconnectPolicy.ResolveUnknown(probe, _reconnectAttempts, MaxReconnectAttempts);
            }
            else
            {
                decision = StreamReconnectPolicy.ResolveStallProbe(probe, _reconnectAttempts, MaxReconnectAttempts);
            }

            ChildDiag($"reconnect: 主动探测解析 mode={mode} probe={probe} endKind={nowEnd.Kind} error={nowEnd.ErrorCode} " +
                      $"attempts={_reconnectAttempts} packetsAtStart={packetsAtStart} → {decision}");

            switch (decision)
            {
                case ReconnectDecision.BeginReconnect:
                    overlayOwned = false;   // BeginReconnectAsync 接手遮罩（显示重连进度）
                    await BeginReconnectAsync($"{mode}:{probe}");
                    break;

                case ReconnectDecision.GiveUp:
                    overlayOwned = false;
                    await GiveUpReconnectAsync();
                    break;

                case ReconnectDecision.CloseAppExit:
                case ReconnectDecision.CloseHostError:
                case ReconnectDecision.CloseNoGame:
                case ReconnectDecision.CloseRefused:
                case ReconnectDecision.CloseServiceStopped:
                case ReconnectDecision.CloseUnknownReachable:
                    overlayOwned = false;
                    CloseForTerminal(decision, nowEnd, $"{mode}:{probe}");
                    break;

                case ReconnectDecision.Wait:
                    // 停滞探测发现主机仍连且原应用在运行：保持画面，等 MLC 终止/明确网络错误或包恢复；
                    // 下一轮探测由看门狗冷却间隔限制。
                    break;

                default:
                    // ProbeStall/ProbeUnknown/Ignore 等：交给下一拍看门狗（带冷却）。
                    break;
            }
        }
        catch (Exception ex)
        {
            ChildDiag($"reconnect: 主动探测异常 mode={mode} {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            if (overlayOwned && _overlayVisible && !_closed)
            {
                HideReconnectOverlay();
            }
            _unknownProbeRunning = false;
        }
    }

    /// <summary>
    /// 后台主机探测（不阻塞 UI）：先 TCP 连接 HTTPS 端口（超时/不可达=网络失联证据；连接被拒绝=服务已停止），
    /// TCP 可达后再用现有客户端身份 HTTPS 查 /serverinfo 的 currentgame（不再用会混淆失败与 0 的 GetCurrentGame）。
    /// TCP 已达后任何证书/TLS/HTTP/XML 失败都不算网络中断证据，返回 Refused/ReachableUnknown。
    /// </summary>
    private async Task<HostProbeOutcome> ProbeHostForReconnectAsync()
    {
        var host = _host;
        var httpsPort = Math.Max(1, _settings.HostPort - 5);
        try
        {
            using var tcp = new TcpClient();
            using var cts = new System.Threading.CancellationTokenSource(HostProbeTimeoutMs);
            try
            {
                await tcp.ConnectAsync(host, httpsPort, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return HostProbeOutcome.NetworkError;   // 连接超时：网络失联证据
            }
            catch (SocketException ex)
            {
                return StreamReconnectPolicy.ClassifySocketConnectFailure(ex.SocketErrorCode);
            }
            catch
            {
                return HostProbeOutcome.Refused;        // 非网络异常（参数/地址族等）不算网络中断
            }

            if (!tcp.Connected)
            {
                return HostProbeOutcome.NetworkError;
            }

            // TCP 已可达：主机在线。继续用现有证书/身份查 /serverinfo（currentgame），任何失败都不算网络原因。
            var query = Task.Run(() =>
            {
                try
                {
                    var uniqueId = CredStore.GetOrCreateUid();
                    var target = $"/serverinfo?uniqueid={Uri.EscapeDataString(uniqueId)}&uuid={Uri.EscapeDataString(uniqueId)}&clientname={StreamClientName}";
                    var pinned = string.IsNullOrWhiteSpace(_settings.HostCertSha256)
                        ? null
                        : _settings.HostCertSha256.Trim().ToLowerInvariant();
                    if (!NativeTls.TryGet(host, httpsPort, target, CredStore.CrtPath, CredStore.KeyPath,
                            out var body, out _, expectedPin: pinned))
                    {
                        return HostProbeOutcome.Refused;   // 证书/TLS/HTTP/读失败：主机可达，不算网络失联
                    }

                    var root = System.Xml.Linq.XElement.Parse(body);
                    var code = root.Attribute("status_code")?.Value;
                    if (!string.Equals(code, "200", StringComparison.Ordinal))
                    {
                        return HostProbeOutcome.Refused;   // 主机的 HTTP/XML 错误响应
                    }

                    var gameText = root.Element("currentgame")?.Value;
                    if (!int.TryParse(gameText, out var currentGame))
                    {
                        return HostProbeOutcome.ReachableUnknown;
                    }

                    return currentGame == _appId ? HostProbeOutcome.GameRunning : HostProbeOutcome.NoGameOrOther;
                }
                catch
                {
                    return HostProbeOutcome.Refused;
                }
            });

            if (await Task.WhenAny(query, Task.Delay(3000)) != query)
            {
                return HostProbeOutcome.Refused;   // TCP 可达但 HTTPS 查询迟迟不返回：不是网络失联证据
            }

            return await query;
        }
        catch (SocketException ex)
        {
            return StreamReconnectPolicy.ClassifySocketConnectFailure(ex.SocketErrorCode);
        }
        catch
        {
            return HostProbeOutcome.Refused;
        }
    }

    /// <summary>读当前会话累计收到的视频包数（探测前后比较用；失败按 0）。</summary>
    private long ReadPacketCount()
    {
        try
        {
            if (_video is { } video)
            {
                var (packets, _, _) = video.StreamStats();
                return packets;
            }
        }
        catch
        {
        }
        return 0;
    }

    /// <summary>探测期间视频包是否增长过：有增长说明探测结果已过时，应丢弃（不重连也不关窗）。</summary>
    private bool HasReceivedPacketsSince(long packetsAtStart)
        => ReadPacketCount() > packetsAtStart;

    private void StartClipboardSync()
    {
        if (_clipboardHooked)
        {
            return;
        }

        _clipboardHooked = true;

        try { Clipboard.ContentChanged += Clipboard_ContentChanged; } catch { }

        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ClipboardPollPolicy.IdleIntervalMs) };
        _clipboardTimer.Tick += (_, _) => PollHostClipboard();
        _clipboardTimer.Start();
    }

    /// <summary>记录本次由本程序写入剪贴板后的序号；同时让旧的延迟图文发送和旧本地文件发布失效。</summary>
    private void MarkSelfClipboardWrite()
    {
        _clipboardChangeToken++;                // 旧防抖发送作废，避免把刚收到的主机内容再发回去
        CancelPendingFileOfferPublish();       // 旧文件发布作废，旧结果/异常不得再提示

        var sequence = GetClipboardSequenceNumber();
        _selfClipboardSequence = sequence;
        _hasSelfClipboardSequence = sequence != 0;   // 0 不作为自写标记，避免永久屏蔽后续复制
    }

    private bool IsSelfClipboardWrite()
    {
        if (!_hasSelfClipboardSequence || _selfClipboardSequence == 0)
        {
            return false;
        }

        return GetClipboardSequenceNumber() == _selfClipboardSequence;
    }

    /// <summary>按当前状态（空闲 / 发布后短期加速 / 分块仍在处理）调整轮询间隔。</summary>
    private void UpdateClipboardPollTimer()
    {
        if (_closed || _clipboardTimer is null)
        {
            return;
        }

        var interval = TimeSpan.FromMilliseconds(
            _clipboardPollPolicy.IntervalMs(Environment.TickCount64, _chunkDispatcher.IsBusy));
        if (_clipboardTimer.Interval != interval)
        {
            _clipboardTimer.Interval = interval;
        }
    }

    private void Clipboard_ContentChanged(object? sender, object e)
    {
        if (_closed || _suppressClipboardSend || IsSelfClipboardWrite() || _video is null)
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
        if (_closed || token != _clipboardChangeToken)
        {
            return;
        }

        await SendLocalClipboardAsync(token);
    }

    private async Task SendLocalClipboardAsync(int? expectedToken = null)
    {
        var token = expectedToken ?? _clipboardChangeToken;
        try
        {
            if (_closed || token != _clipboardChangeToken)
            {
                return;
            }

            var content = Clipboard.GetContent();
            if (content is null)
            {
                return;
            }


            // 图片优先（复制截图时剪贴板里通常同时有位图和一段文本描述）
            if (_settings.ClipboardImageSync && content.Contains(StandardDataFormats.Bitmap))
            {
                var png = await EncodeClipboardImagePngAsync(content);
                if (_closed || token != _clipboardChangeToken)
                {
                    return;
                }

                if (png is { Length: > 0 })
                {
                    if (png.Length > 65000)
                    {
                        // 超过控制帧上限：先传 HTTPS blob，再发 kind=3 引用
                        await UploadClipboardImageAsync(png, token);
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
            if (_closed || token != _clipboardChangeToken)
            {
                return;
            }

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

    /// <summary>把主机推来的 PNG 写进系统剪贴板；序号过期或已关窗时不写入。</summary>
    private Task<bool> SetClipboardImageAsync(byte[] png)
        => SetClipboardImageAsync(png, _clipboardChangeToken);

    private async Task<bool> SetClipboardImageAsync(byte[] png, int token)
    {
        if (_closed || token != _clipboardChangeToken)
        {
            return false;
        }

        try
        {
            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            if (_closed || token != _clipboardChangeToken)
            {
                return false;
            }

            stream.Seek(0);

            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));

            _suppressClipboardSend = true;
            try
            {
                Clipboard.SetContent(package);
                MarkSelfClipboardWrite();
            }
            finally
            {
                _suppressClipboardSend = false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>大图：先 POST 到主机的 /api/v1/clipboard/blob，再发 kind=3 引用。</summary>
    private async Task UploadClipboardImageAsync(byte[] png, int? expectedToken = null)
    {
        var token = expectedToken ?? _clipboardChangeToken;
        try
        {
            if (_closed || token != _clipboardChangeToken)
            {
                return;
            }

            var cert = CredStore.CrtPath;
            var key = CredStore.KeyPath;
            var host = _host;

            var (id, error) = await Task.Run(() =>
            {
                var ok = NativeTls.TryUploadBlob(host, _settings.HostPort - 5, "image/png", png, cert, key, out var blobId, out var err);
                return ok ? (Id: blobId, Error: string.Empty) : (Id: string.Empty, Error: err);
            });
            if (_closed || token != _clipboardChangeToken)
            {
                return;
            }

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
        var token = _clipboardChangeToken;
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
            if (_closed || token != _clipboardChangeToken)
            {
                return;
            }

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

                if (await SetClipboardImageAsync(bytes, token))
                {
                    ChildDiag($"clipboard ← host image {bytes.Length} bytes (blob id={id})");
                }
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
        if (_closed || _clipboardPollBusy)
        {
            return;
        }

        _clipboardPollBusy = true;
        try
        {
            // 空闲时一次只取一包；发布后短期或分块活动时按策略在有界批量内取队列。
            for (var i = 0; i < ClipboardPollPolicy.MaxItemsPerPoll; i++)
            {
                if (_closed || _video is null)
                {
                    break;
                }

                var now = Environment.TickCount64;
                var chunkBusy = _chunkDispatcher.IsBusy;
                if (i >= _clipboardPollPolicy.BatchLimit(now, chunkBusy) || _chunkDispatcher.IsFull)
                {
                    break;
                }

                var item = _video.PollClipboard();
                if (item is null)
                {
                    break;
                }

                var (kind, payload) = item.Value;
                if (payload.Length == 0)
                {
                    continue;
                }

                if (kind == 2)
                {
                    // PNG 图片：设置里关掉就直接丢掉
                    if (!_settings.ClipboardImageSync)
                    {
                        continue;
                    }

                    if (await SetClipboardImageAsync(payload))
                    {
                        ChildDiag($"clipboard ← host image {payload.Length} bytes");
                    }
                    continue;
                }
                if (kind == 3)
                {
                    // 图片/文件各自的开关在 DownloadClipboardRefAsync 里按 mime 判断
                    await DownloadClipboardRefAsync(System.Text.Encoding.UTF8.GetString(payload));
                    continue;
                }
                if (kind == 4)
                {
                    // 主机复制的文件（offer）：放进剪贴板，粘贴时才传输。
                    // 写入后的剪贴板序号在 ReceiveHostFilesAsync 里登记，只忽略本次自写回声，不设全局时间窗。
                    _ = ReceiveHostFilesAsync(System.Text.Encoding.UTF8.GetString(payload));
                    continue;
                }
                if (kind == 5)
                {
                    // 主机粘贴了我们在客户端复制的文件：按 offset 读本地文件并 POST 回去。
                    // 立即转入快速轮询，并在本轮有界批量里继续取后续分块；I/O 交给有界后台工作循环。
                    now = Environment.TickCount64;
                    _clipboardPollPolicy.OnChunkObserved(now);
                    var request = System.Text.Encoding.UTF8.GetString(payload);
                    var host = _host;
                    var httpsPort = _settings.HostPort - 5;
                    if (!_chunkDispatcher.TryEnqueue(request, host, httpsPort))
                    {
                        ChildDiag("clipboard ← host chunk 队列已满，暂停取队列");
                        break;
                    }

                    continue;
                }

                if (kind != 1)
                {
                    continue;
                }

                var text = System.Text.Encoding.UTF8.GetString(payload);
                if (string.IsNullOrEmpty(text) || text == _lastClipboardText)
                {
                    continue;
                }

                _lastClipboardText = text;

                // 写系统剪贴板：期间抑制回发，避免"主机→本地→又发回主机"的回声
                _suppressClipboardSend = true;
                try
                {
                    var package = new DataPackage();
                    package.SetText(text);
                    Clipboard.SetContent(package);
                    MarkSelfClipboardWrite();
                }
                finally
                {
                    _suppressClipboardSend = false;
                }

                ChildDiag($"clipboard ← host {text.Length} chars");
            }
        }
        catch
        {
        }
        finally
        {
            _clipboardPollBusy = false;
            UpdateClipboardPollTimer();
        }
    }


    private CancellationTokenSource? _fileOfferPublishCts;
    private int _fileOfferPublishVersion;

    /// <summary>
    /// 本地剪贴板里出现文件时，把列表发给主机（剪贴板帧 kind=4，客户端→主机方向）。
    /// 主机粘贴时再通过 kind=5 逐块来取，所以这里只发元数据，不传内容。
    /// </summary>
    private async void OnClipboardContentChanged(object? sender, object e)
    {
        var version = -1;
        var readingLocal = false;
        try
        {
            if (_closed || _suppressClipboardSend || IsSelfClipboardWrite())
            {
                return;
            }

            CancelPendingFileOfferPublish();
            version = _fileOfferPublishVersion;

            readingLocal = true;
            var content = Clipboard.GetContent();
            if (content is null || !content.Contains(StandardDataFormats.StorageItems))
            {
                readingLocal = false;
                return;
            }

            // 本地复制了文件：推进序号令牌，使仍在进行的接收写入和旧防抖发送全部过期。
            // （普通图文复制由 Clipboard_ContentChanged 推进令牌，这里不能重复推进，否则会作废其防抖任务。）
            _clipboardChangeToken++;
            var items = await content.GetStorageItemsAsync();
            readingLocal = false;
            if (_closed || version != _fileOfferPublishVersion)
            {
                return;
            }

            if (items is null || items.Count == 0)
            {
                ShowFileOfferFailure(HostFileOffer.PublishStatus.Empty, _settings.FileTransferMaxMb);
                return;
            }

            var cts = new CancellationTokenSource();
            _fileOfferPublishCts = cts;
            try
            {
                HostFileOffer.Logger ??= ChildDiag;
                var maxMb = _settings.FileTransferMaxMb;
                var maxTotalBytes = maxMb <= 0 ? 0 : (long)maxMb * 1024 * 1024;
                var result = await HostFileOffer.PublishAsync(items, maxTotalBytes, cts.Token);
                if (_closed || version != _fileOfferPublishVersion || cts.IsCancellationRequested)
                {
                    return;
                }

                ChildDiag($"file offer → host status={result.Status} files={result.FileCount} items={items.Count}");
                ShowFileOfferResult(result, maxMb);
            }
            finally
            {
                if (ReferenceEquals(_fileOfferPublishCts, cts))
                {
                    _fileOfferPublishCts = null;
                }

                cts.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            // 被更新的本地复制或关窗取消：旧发布作废，不提示失败。
        }
        catch (Exception ex)
        {
            if (!_closed && (version < 0 || version == _fileOfferPublishVersion))
            {
                ChildDiag($"file offer：监听异常 {ex.GetType().Name}");
                ShowFileOfferFailure(
                    readingLocal ? HostFileOffer.PublishStatus.Unavailable : HostFileOffer.PublishStatus.SendFailed,
                    _settings.FileTransferMaxMb);
            }
        }
    }

    /// <summary>取消仍在进行的旧文件发布；由新复制或关窗触发，旧调用自行收尾并释放令牌源。</summary>
    private void CancelPendingFileOfferPublish()
    {
        _fileOfferPublishVersion++;
        var cts = _fileOfferPublishCts;
        _fileOfferPublishCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
    }

    /// <summary>发布结果提示：成功只按实际可待粘贴的 FileCount 计数；失败提示不受大小限制或成功提示开关影响。</summary>
    private void ShowFileOfferResult(HostFileOffer.PublishResult result, int maxMb)
    {
        if (result.Status == HostFileOffer.PublishStatus.Success && result.FileCount > 0)
        {
            _clipboardPollPolicy.OnPublishSent(Environment.TickCount64);
            UpdateClipboardPollTimer();
            if (_settings.FileTransferNotifySuccess)
            {
                _video?.SetToast($"客户端已准备{result.FileCount}个文件，粘贴时开始传输", 3000);
            }

            return;
        }

        if (result.Status == HostFileOffer.PublishStatus.Success)
        {
            ShowFileOfferFailure(HostFileOffer.PublishStatus.SendFailed, maxMb);
            return;
        }

        ShowFileOfferFailure(result.Status, maxMb);
    }

    private void ShowFileOfferFailure(HostFileOffer.PublishStatus status, int maxMb)
    {
        var video = _video;
        if (video is null)
        {
            return;
        }

        switch (status)
        {
            case HostFileOffer.PublishStatus.Empty:
                video.SetToast("所选内容没有可发送文件，请选择非空文件夹或文件后重试", 5000);
                break;
            case HostFileOffer.PublishStatus.Unavailable:
                video.SetToast("有文件或文件夹无法读取，请确认路径与读取权限后重试", 6000);
                break;
            case HostFileOffer.PublishStatus.Duplicate:
                video.SetToast("存在同名文件或文件夹，请改名或分开复制后重试", 6000);
                break;
            case HostFileOffer.PublishStatus.TooLarge:
                video.SetToast($"文件总大小超过设定值（{maxMb}MB），请减少文件或调高限制后重试", 6000);
                break;
            case HostFileOffer.PublishStatus.ManifestTooLarge:
                video.SetToast("文件清单过长，请减少文件数量或拆分文件夹后重试", 6000);
                break;
            case HostFileOffer.PublishStatus.SendFailed:
            default:
                video.SetToast("发送文件列表失败，请确认仍连接主机后重试", 5000);
                break;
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
        FileTransfer.Logger ??= ChildDiag;
        if (!FileTransfer.TryParseOffer(json, out var offer, out var parseError))
        {
            ChildDiag($"file transfer：offer 解析失败（{parseError}）");
            _video?.SetToast("文件清单无效，请让主机重新复制", 5000);
            return Task.CompletedTask;
        }

        try
        {
            // 大小上限：超过设置值（默认 1 GB）整批忽略。TotalSize 已由清单校验保证与文件总和一致。
            var maxMb = _settings.FileTransferMaxMb;
            if (maxMb > 0)
            {
                var limit = (long)maxMb * 1024 * 1024;
                if (offer.TotalSize > limit)
                {
                    ChildDiag($"file transfer：忽略 offer 大小 {offer.TotalSize} 字节，" +
                              $"超过上限 {maxMb} MB");
                    _video?.SetToast($"文件大小超过设定值（{maxMb}MB），将不会复制", 6000);
                    return Task.CompletedTask;
                }
            }

            // 清单已由 FileTransfer.TryParseOffer 严格校验：按原顺序逐项登记，不跳过、不重新索引。
            var files = offer.FileCount;
            if (files == 0)
            {
                ChildDiag("file transfer：offer 仅包含目录，没有可粘贴的文件");
                _video?.SetToast("没有可粘贴的文件，请让主机选择文件后重试", 5000);
                return Task.CompletedTask;
            }

            // 只放虚拟剪贴板，**不预先下载**：Explorer 粘贴时才通过 RemoteFileStream
            // 按需从主机拉数据（HostDownloadStream），它自己的复制窗口就是进度条。
            WindowsVirtualClipboard.Logger = ChildDiag;

            var host = _host;
            var httpsPort = _settings.HostPort - 5;
            var notify = _settings.FileTransferNotifySuccess;

            var clipboard = new WindowsVirtualClipboard();
            for (var i = 0; i < offer.Files.Count; i++)
            {
                var entry = offer.Files[i];
                if (entry.Dir)
                {
                    clipboard.Add(entry.Path, 0, true);
                }
                else
                {
                    var fileIndex = i;
                    var fileSize = entry.Size;
                    clipboard.Add(entry.Path, fileSize, false, null, () => new HostDownloadStream(
                        host,
                        httpsPort,
                        $"/api/v1/file-transfer/{offer.Id}/{fileIndex}",
                        fileSize));
                }
            }

            ChildDiag($"file transfer：虚拟剪贴板 entries={offer.Files.Count} files={files}");
            var hr = 0;
            // 同步发布期间防重入；成功后登记剪贴板序号，异步回声按序号精确忽略（与 notify 无关）。
            _suppressClipboardSend = true;
            try
            {
                hr = clipboard.Publish();
                if (hr == 0)
                {
                    MarkSelfClipboardWrite();
                }
            }
            finally
            {
                _suppressClipboardSend = false;
            }

            if (hr != 0)
            {
                ChildDiag($"file transfer：虚拟剪贴板失败（hr=0x{hr:X8}）");
                _video?.SetToast("放入剪贴板失败，请复制文件后重试", 5000);
            }
            else if (notify)
            {
                _video?.SetToast($"主机端已准备{files}个文件，粘贴时开始传输", 5000);
            }




        }
        catch (Exception ex)
        {
            ChildDiag($"file transfer：放剪贴板异常 {ex.GetType().Name}");
            _video?.SetToast("放入剪贴板失败，请复制文件后重试", 5000);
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

    // ---------------- 手柄生命周期（GamepadInput + GamepadBridge） ----------------
    // 所有调用只在 UI 线程；演示流不创建也不轮询；任何失败只记日志，不影响串流。

    private static void GamepadDiag(string message) => ChildDiag("gamepad: " + message);

    /// <summary>清除原生层的手动虚拟手柄类型偏好（传 Auto=0，同时把启动位图置 0）。失败只记日志。</summary>
    private void ClearGamepadLaunchPreference(string reason)
    {
        try
        {
            GamepadBridge.SetLaunchOptions(0, (int)GamepadMode.Auto);
            ChildDiag($"gamepad: 已清除手动类型偏好（{reason}）");
        }
        catch (Exception ex)
        {
            ChildDiag($"gamepad: 清除类型偏好失败（{reason}，已忽略）：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 每次真实 StartStream 前（UI 线程）：首次按会话快照创建 GamepadInput（统一手柄开关 + 虚拟手柄类型），
    /// 枚举设备得到启动位图；随后用 GamepadBridge.SetLaunchOptions 下发启动位图与虚拟类型偏好。
    /// 偏好规则：手动模式且准备成功时保留（无设备也保留，便于串流中热插拔按该类型上报）；
    /// 自动识别、手柄禁用、构造/准备失败（含 SDL 初始化失败）与演示流一律清偏好。
    /// </summary>
    private void PrepareGamepadForStart()
    {
        if (!_demo && !_gamepadInitDone)
        {
            // 统一开关与虚拟手柄类型在首次准备时定型为会话快照：之后即使设置变化、重连或按新参数重启，
            // 本次串流都沿用同一快照；手柄关闭也置 _gamepadInitDone，重连时不会误开启。
            _gamepadInitDone = true;
            var enabled = _settings.GamepadEnabled;
            var mode = _settings.VirtualGamepadMode ?? GamepadMode.Auto;
            _gamepadModeForStream = Enum.IsDefined(typeof(GamepadMode), mode) ? mode : GamepadMode.Auto;
            if (enabled)
            {
                try
                {
                    // 统一开关启用全部手柄：Xbox / DualSense 两路都传 true，实体仍按各自类别自动识别。
                    // 第四参：虚拟手柄类型（0 自动识别 / 1 Xbox 360 / 2 DS4 / 3 DS5），构造后整场会话固定
                    _gamepad = new GamepadInput(GamepadDiag, enabled, enabled, _gamepadModeForStream);
                    ChildDiag($"gamepad: 会话快照 enabled={enabled} mode={_gamepadModeForStream}");
                }
                catch (Exception ex)
                {
                    _gamepad = null;   // 初始化失败 / SDL 缺失：串流继续，本次只是没有手柄输入
                    ChildDiag($"gamepad: 初始化失败（串流继续）：{ex.GetType().Name} {ex.Message}");
                }
            }
            else { ChildDiag("gamepad: 手柄开关关闭，本次串流不启用手柄"); }
        }

        var mask = 0;
        var prepared = false;
        _gamepadPrepared = false;
        try
        {
            if (_gamepad is not null)
            {
                mask = _gamepad.Prepare();
                // SdlFailed=true 表示 SDL 初始化失败（视为失败：不 Tick 且清偏好）；false 且 mask=0 只是暂无设备
                prepared = !_gamepad.SdlFailed;
            }
        }
        catch (Exception ex)
        {
            mask = 0;   // Prepare 失败：仍要下发 0，不能把上一次的启动位图带给新会话
            prepared = false;
            ChildDiag($"gamepad: Prepare 失败（已忽略，串流继续）：{ex.GetType().Name} {ex.Message}");
        }

        // 手动模式 + 准备成功（含 mask=0 的热插拔等待）→ 保留偏好；自动 / 禁用 / 失败 → 传 0 清偏好
        var modeForHost = prepared && _gamepadModeForStream != GamepadMode.Auto ? (int)_gamepadModeForStream : 0;
        try
        {
            GamepadBridge.SetLaunchOptions(mask, modeForHost);
            _gamepadPrepared = prepared;
        }
        catch (Exception ex)
        {
            ChildDiag($"gamepad: SetLaunchOptions 失败（本次不轮询手柄，串流继续）：{ex.GetType().Name} {ex.Message}");
        }

        ChildDiag($"gamepad: prepare mask=0x{mask:X} mode={_gamepadModeForStream} hostMode={modeForHost} prepared={_gamepadPrepared} demo={_demo}");
        if (_gamepadPrepared) { StartGamepadTimer(); } else { _gamepadTimer?.Stop(); }
    }

    /// <summary>StopStream 之前（UI 线程）：停止并解绑轮询表，再 Suspend（停震/清键），直到下一次 Prepare 才恢复 Tick。</summary>
    private void SuspendGamepadForStop()
    {
        _gamepadPrepared = false;
        if (_gamepadTimer is not null)
        {
            _gamepadTimer.Stop();
            _gamepadTimer.Tick -= GamepadTimer_Tick;
            _gamepadTimer = null;
        }

        if (_gamepad is null) { return; }
        try { _gamepad.Suspend(); ChildDiag("gamepad: 已挂起（停表/停震/清键）"); }
        catch (Exception ex) { ChildDiag($"gamepad: Suspend 异常（已忽略）：{ex.GetType().Name} {ex.Message}"); }
    }

    /// <summary>UI 线程约 8ms 一拍（DispatcherQueueTimer）；无实体手柄时 Tick 内部自查连接并快速返回，不忙等。</summary>
    private void StartGamepadTimer()
    {
        if (_gamepadTimer is null)
        {
            _gamepadTimer = DispatcherQueue.CreateTimer();
            _gamepadTimer.Interval = TimeSpan.FromMilliseconds(8);
            _gamepadTimer.IsRepeating = true;
            _gamepadTimer.Tick += GamepadTimer_Tick;
        }

        if (!_gamepadTimer.IsRunning) { _gamepadTimer.Start(); }
    }

    private void GamepadTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_closed || _gamepad is null || !_gamepadPrepared) { sender.Stop(); return; }

        try
        {
            // 失焦只发中立、回到前台重新上报真实状态，由 Tick 内部处理；焦点必须是真正的串流窗口（见 IsStreamForeground）。
            _gamepad.Tick(IsStreamForeground());
        }
        catch (Exception ex)
        {
            if (Environment.TickCount64 - _lastGamepadErrorLogTick > 5000)
            {
                _lastGamepadErrorLogTick = Environment.TickCount64;
                ChildDiag($"gamepad: Tick 异常（已忽略，串流继续）：{ex.GetType().Name} {ex.Message}");
            }
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);

    /// <summary>
    /// 手柄焦点：GetForegroundWindow 必须是实际串流顶层窗口（均为顶层，直接比较）。
    /// Win32 串流时前台是原生 SUI 顶层窗口（WinUI 窗口已 AppWindow.Hide，Activated 不可靠），只有备用路径才看 _streamHwnd。
    /// </summary>
    private bool IsStreamForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) { return false; }

        if (_childVideoCreated && _video is { } video)
        {
            try
            {
                var native = video.StreamWindowHandle;   // SUI 顶层窗口；备用路径未创建 SUI 时为 0，退回 _streamHwnd
                if (native != IntPtr.Zero) { return fg == native && !IsIconic(native); }
            }
            catch { /* 旧原生库无此导出：退回 WinUI 窗口 */ }
        }

        return _streamHwnd != IntPtr.Zero && fg == _streamHwnd && !IsIconic(_streamHwnd);
    }
    /// <summary>把原生子窗口摆到视频矩形上（含信箱留边）。</summary>
    private void UpdateChildVideoRect()
    {
        if (_closed)
        {
            return;
        }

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
            var video = _video ??= VideoSurface.CreateWin32Stream();
            // 建窗前只预选交换链格式；负返回必须安全关窗，不能继续建窗/起流。
            if (!PreselectHdrForStreamWindow(video))
            {
                return;
            }

            // 材质也要在显示前下发：原生窗口会等在 DWM 材质和视频子窗口就绪后才首次显示。
            video.SetBackdrop(_settings.BackdropKind);
            var rc2 = video.CreateStreamWindow($"{App.ProductName} {Locale.T("串流")} - {_host}", winW, winH);
            ChildDiag($"CreateStreamWindow rc={rc2}");

            if (rc2 == 0)
            {
                video.SetLoggingEnabled(MainWindow.LoggingEnabled);   // 跟随设置页的诊断日志开关
                video.SetMoveCallback(RepositionPanelNow);   // 窗口一移动就实时挪面板
            }

            if (rc2 == 0)
            {
                _childVideoCreated = true;
                AppWindow.Hide();          // 串流窗口改成纯 Win32，WinUI 窗口收起来
                ApplyStreamWindowIcon();   // 原生窗口的图标
                ApplyMouseOptions();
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

            ApplyMouseOptions();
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
        // 超时、阶段停滞或 state=-1 都不能证明主机不支持 HDR：绝不再自动降级重连或重新 launch。
        _connectTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _connectTimeoutTimer.Tick += (_, _) =>
        {
            _connectTimeoutTimer?.Stop();
            if (_closed || _video is not { } video || _childVideoCreated == false)
            {
                return;
            }

            // 已经出画面就不算超时
            if (video.DecodedFrames > 0)
            {
                return;
            }

            var hint = _sessionHdrMode != 0
                ? "\n" + Locale.T("如果启用了 HDR，可在设置中关闭 HDR 后重试。")
                : string.Empty;
            video.ShowWindowError("连接超时", "20 秒内没有收到视频画面，请检查主机是否在线或换一台试试。" + hint);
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
        _handshakeComplete = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _stageTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (_closed || _video is null || timer != _stageTimer || _reconnecting || _restarting || _firstFrameShown)
            {
                timer.Stop();
                return;
            }

            try
            {
                var (state, stage) = _video.StreamStatus();

                // RTSP 成功时编码器可能仍在初始化。只由本轮首帧收起等待提示。
                if (state == 2)
                {
                    if (!_handshakeComplete)
                    {
                        _handshakeComplete = true;
                        _nativeWaitRaw = "已连接，正在等待首帧…";
                        _nativeWaitFromStage = false;
                        _nativeWaitHdrHint = false;
                        _video.SetWindowStatus(Locale.T(_nativeWaitRaw));
                        ChildDiag($"startup: handshake elapsed={Environment.TickCount64 - _sessionStartTick}ms decoded={_video.DecodedFrames}");
                    }
                    return;
                }
                if (_handshakeComplete && state == 0 && !_endingRemoteApp)
                {
                    timer.Stop();
                    _lostBeforeFirstFrame = true;
                    ChildDiag($"startup: 首帧前连接已终止 stage={stage} packets={_video.StreamStats().Packets} " +
                              $"decoded={_video.DecodedFrames} elapsed={Environment.TickCount64 - _sessionStartTick}ms");
                    return;
                }

                // 只显示"正在建立"阶段的真实进度；idle/stopped 之类的占位不要刷到遮罩上
                if (state == 1 && !string.IsNullOrWhiteSpace(stage) && stage != "idle")
                {
                    _nativeWaitRaw = stage;
                    _nativeWaitFromStage = true;
                    _nativeWaitHdrHint = false;
                    _video.SetWindowStatus(StreamTextLocalizer.Stage(stage));
                }

                if (state == -1)
                {
                    timer.Stop();
                    ChildDiag($"startup: 建连失败 stage={stage} elapsed={Environment.TickCount64 - _sessionStartTick}ms");
                    // 不自动降级/重拉：保留原阶段错误，仅给出手动切 SDR 的保守建议；
                    // 未出帧时由总超时提示收尾（看门狗仍按现有普通重连规则处理明确网络分类）。
                    var hint = _sessionHdrMode != 0
                        ? HdrRetryHint
                        : string.Empty;
                    _nativeWaitRaw = stage;
                    _nativeWaitFromStage = true;
                    _nativeWaitHdrHint = _sessionHdrMode != 0;
                    _video.SetWindowStatus(StreamTextLocalizer.Stage(stage) + Locale.T(hint));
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
        if (_closed || _terminalCloseIssued || _video is not { } video)
        {
            return;
        }

        if (_demo)
        {
            // 原生子窗口模式也要能播演示流：直接把本地 H.264 当网络包喂进去，
            // 否则窗口里只有背景色（0 fps），本地就没法验证"面板遮挡视频"这类问题。
            var demoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "test-1080p60.h264");
            var started = video.StartDemoFile(demoPath, 60.0);
            StreamText.Text = started ? "演示流（原生子窗口）" : $"演示流启动失败：{demoPath}";
            return;
        }

        // 窗口可能已经存在（复用）；以实际显示输出为准，不能仅凭偏好向主机请求 HDR。
        var hdr = PrepareHdrForStart(video, _settings.HdrMode);
        if (hdr.Action == HdrStartAction.CloseWithoutStart)
        {
            return;
        }

        // 普通启动（Win32 顶层串流窗口 / 原生子窗口）：真实 StartStream 前先在 UI 线程 Prepare 并下发启动位图
        PrepareGamepadForStart();

        _streamEpoch++;
        var rc = video.StartStream(
            _host, _settings.Width, _settings.Height, _settings.Fps, _settings.BitrateKbps,
            _appId, _settings.Codec, hdr.EffectiveHdrMode, _settings.HostPort, _settings.HostCertSha256);

        if (_useWin32Stream)
        {
            // 告诉原生窗口流的宽高比，窗口缩放时做 letterbox 而不是拉伸
            _sessionStartTick = Environment.TickCount64;
            ChildDiag($"startup: StartStream rc={rc} decoded={video.DecodedFrames} codec={_settings.Codec}");
            video.SetVideoAspect(_settings.Width, _settings.Height);
            var initialStatus = rc == 0
                ? "正在建立视频会话…"
                : $"启动失败：MS_Start 返回 {rc}";
            _nativeWaitRaw = initialStatus;
            _nativeWaitFromStage = false;
            _nativeWaitHdrHint = false;
            video.SetWindowStatus(Locale.T(initialStatus));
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
    private readonly DispatcherTimer _windowPollTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private void WindowPollTimer_Tick(object? sender, object e)
    {
        if (_closed || _video is not { } video)
        {
            return;
        }

        // Win32 串流时前台是原生 SUI 窗口，WinUI 的 Activated/LostFocus 收不到；
        // 每拍核对真实前台，一旦失焦就把本会话已转发仍按下的键和鼠标键抬起（未锁指针时也生效）。
        // 只走 ReleaseAllInput（释放两个已按集合、清指针跟踪），不碰锁定/游戏菜单/重连等其它状态。
        if (!IsStreamForeground() &&
            (_keysDown.Count > 0 || _mouseButtonsDownAsSent.Count > 0 || _pointerTracking))
        {
            ReleaseAllInput();
        }

        if (_useWin32Stream && _childVideoCreated && video.IsStreamWindowClosed())
        {
            Close();  // Closed 等待正在执行的原生操作后统一销毁窗口。
            return;
        }
        if (_reconnecting || _restarting)
        {
            return;
        }

        if (!_demo && !_firstFrameShown && video.DecodedFrames > 0 &&
            video.StreamStats() is { Connected: true, Packets: > 0 } stats)
        {
            _firstFrameShown = true;
            _lostBeforeFirstFrame = false;
            _wasConnected = true;
            _nativeWaitRaw = null;
            _nativeWaitHdrHint = false;
            _stageTimer?.Stop();
            _connectTimeoutTimer?.Stop();
            ChildDiag($"startup: 首帧 decoded={video.DecodedFrames} packets={stats.Packets} elapsed={Environment.TickCount64 - _sessionStartTick}ms");
            if (_useWin32Stream && _childVideoCreated && !_overlayVisible)
            {
                video.SetWindowVideoReady(true);
                video.SetWindowStatus(string.Empty);
            }
        }

        if (_useWin32Stream && _childVideoCreated && video.TakePanelOpenRequest())
        {
            video.SetPanelApplyCallback(_panelApplyDelegate ??= new VideoSurface.PanelApplyDelegate(OnPanelApply));
            ShowFluentPanel();
        }
    }

    /// <summary>性能浮窗：0.5 s 刷新一次 fps / 编解码 / 网络 / 丢包 / 码率。</summary>
    private void PerfTimer_Tick(object? sender, object e)
    {
        if (_video is null)
        {
            return;
        }

        var p = _video.GetPerf();
        PerfFps.Text = $"{p.Fps:F0} fps";

        var (_, perfHw) = _video.GetVideoInfo();
        var perfAccel = perfHw ? "GPU" : "CPU";
        var encode = p.EncodeMs > 0 ? p.EncodeMs.ToString("F1") : "—";
        PerfCodec.Text = $"{StreamTextLocalizer.Decoder(_video.DecoderInfo)} ({perfAccel}) · {StreamTextLocalizer.HudLabel("编解码")} {encode} / {p.DecodeMs:F1} ms · {StreamTextLocalizer.HudLabel("帧延迟")} {p.FrameLatencyMs:F1} ms";

        PerfRtt.Text = $"{StreamTextLocalizer.HudLabel("网络")} {p.RttMs:F1} ms";
        PerfLoss.Text = $"{StreamTextLocalizer.HudLabel("丢包")} {p.LossPercent:F1}%";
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
                hudParts.Add(StreamTextLocalizer.Decoder($"{codecName} {hdrName}({(hw ? "GPU" : "CPU")})"));
            }
            if ((_settings.OverlayItems & 4) != 0) { hudParts.Add(StreamTextLocalizer.HudLabel("编解码") + $"{p.EncodeMs:F1} ms/{p.DecodeMs:F1} ms"); }
            if ((_settings.OverlayItems & 4) != 0) { hudParts.Add(StreamTextLocalizer.HudLabel("帧延迟") + $"{p.FrameLatencyMs:F1} ms"); }
            if ((_settings.OverlayItems & 8) != 0) { hudParts.Add(StreamTextLocalizer.HudLabel("网络") + $"{p.RttMs:F1} ms"); }
            if ((_settings.OverlayItems & 16) != 0) { hudParts.Add(StreamTextLocalizer.HudLabel("丢包") + $"{p.LossPercent:F1}%"); }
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
        Title = $"{App.ProductName} {Locale.T("串流")} - {_host} · {_appTitle ?? "Desktop"}  {_settings.Width}×{_settings.Height}@{_settings.Fps}";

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
        if (_closed)
        {
            return;
        }

        if (e.NewSize.Width < 2 || e.NewSize.Height < 2)
        {
            return;
        }

        if (_pointerLocked && !_childVideoCreated)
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
                // 备用路径（ML_CHILDVIDEO=0，纯 WinUI 视频面，仅 8-bit SDR）同样是真实 StartStream：
                // 先按实际输出 Prepare 并下发启动位图；_useChildVideo=false 时策略保证只请求 SDR，绝不误请求 HDR。
                var hdr = PrepareHdrForStart(_video, _settings.HdrMode);
                if (hdr.Action == HdrStartAction.CloseWithoutStart)
                {
                    return;
                }

                PrepareGamepadForStart();
                var rc = _video.StartStream(
                    _host, _settings.Width, _settings.Height, _settings.Fps, _settings.BitrateKbps,
                    _appId, _settings.Codec, hdr.EffectiveHdrMode, _settings.HostPort, _settings.HostCertSha256);
                var codecName = _settings.Codec switch
                {
                    1 => "H.264",
                    2 => "HEVC",
                    3 => "AV1",
                    _ => Locale.T("自动"),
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
        _xamlWaitStage = null;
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
        ExitPointerLock("stream overlay");
        _overlayVisible = true;
        _nativeWaitRaw = null;
        _nativeWaitHdrHint = false;
        _xamlWaitStage = null;
        ReconnectText.Text = text;
        ReconnectSubText.Text = subText;
        ReconnectRing.IsActive = true;
        ReconnectOverlay.Visibility = Visibility.Visible;

        ChildDiag($"overlay show: {text} / {subText} vis={ReconnectOverlay.Visibility} win32={_useWin32Stream}");

        if (_useWin32Stream)
        {
            // 纯 Win32 串流窗口：用原生 layered 遮罩窗口（SUI_SetStatus），
            // WinUI 窗口保持隐藏，不会多出一个窗口
            var nativeText = string.IsNullOrWhiteSpace(subText) ? ReconnectText.Text : ReconnectText.Text + "\n" + ReconnectSubText.Text;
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
        _nativeWaitRaw = null;
        _nativeWaitHdrHint = false;
        _xamlWaitStage = null;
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
        if (_closed || _video is not { } video)
        {
            return;
        }

        // 渲染入口也共用设备丢失检查：发现即只提示一次并按致命失败安全关窗（Win32 路径由看门狗早期兜底）。
        if (CheckDeviceLostAndAbort(video))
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

        if (_reconnecting || _restarting)
        {
            return;  // 原生线程正在收尾或启动，UI 不接管 ML_Frame。
        }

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
            Close();  // 走统一的原生清理，不能丢弃 VideoSurface 的所有权。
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

            // 首帧上屏后把中间的「准备中」浮层收掉
            if (StatusOverlay.Visibility == Visibility.Visible &&
                _video.DecodedFrames > 0 &&
                (streamState == 2 || _demo))
            {
                HideStatus();
            }

            if (_pointerLocked && streamState != 2)
            {
                ExitPointerLock("stream ended");
            }

            if (streamState != 0)
            {
                if (!_useWin32Stream && StatusOverlay.Visibility == Visibility.Visible && !_overlayVisible &&
                    !_reconnecting && !_restarting && !_firstFrameShown)
                {
                    _xamlWaitStage = streamStage;
                }
                ShowXamlStageLine(streamStage);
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
    private readonly Dictionary<int, int> _mouseButtonsDownAsSent = new(); // 本次按下(物理键)实际发给主机的键；中键不互换。
    private int _wheelRemainder;
    private int _wheelHRemainder;
    private bool? _mouseOptionsLastSwap;
    private bool? _mouseOptionsLastReverse;
    private bool _pointerTracking;
    private Windows.Foundation.Point _lastPointerPos;
    private bool _pointerLocked;
    private int? _captureOverride; // 快捷键只改变本次会话，重连不清除用户的释放请求。

    private bool CanCapturePointer() => !_demo && !_closed && !_endingRemoteApp &&
        !_reconnecting && !_restarting && !_overlayVisible && _panelFollowTimer?.IsEnabled != true &&
        _video is { } video && IsStreamForeground() && video.StreamStatus().State == 2 && video.DecodedFrames > 0;

    private void SetSessionCaptureMode(int mode)
    {
        _captureOverride = mode;
        ExitPointerLock("hotkey mode=" + mode);
        ChildDiag($"pointer mode={mode} (session override)");
    }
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

        if (_mouseButtonsDownAsSent.Count == 0 && !_pointerLocked)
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

        var properties = e.GetCurrentPoint(VideoPanel).Properties;
        if (properties.IsHorizontalMouseWheel)
        {
            // 原生横轴约定正数向左；WinUI 正数向右。反转与纵轴同一开关，余数独立累计。
            var horizontal = _wheelHRemainder - properties.MouseWheelDelta;
            var hClicks = horizontal / 120;
            _wheelHRemainder = horizontal % 120;
            if (hClicks != 0)
            {
                _video.SendMouseHScroll(_settings.ReverseScroll ? -hClicks : hClicks);
            }
        }
        else if (properties.MouseWheelDelta != 0)
        {
            // 先按原生未反转的方向换算整格，余数保留到下一次事件，避免高精度滚轮归零。
            var total = _wheelRemainder + properties.MouseWheelDelta;
            var clicks = total / 120;
            _wheelRemainder = total % 120;
            if (clicks != 0)
            {
                _video.SendMouseScroll(_settings.ReverseScroll ? -clicks : clicks);
            }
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

        if (!CanCapturePointer() || (_captureOverride ?? _settings.PointerCaptureMode) == 2) return false;
        if (_childVideoCreated)
        {
            // Win32 视频窗口由 native 独占鼠标约束，不能再使用隐藏的 XAML 面板坐标。
            _video.SetMouseSensitivity(_settings.MouseSensitivity);
            if (!_video.SetPointerLock(true)) return false;
            _pointerLocked = true;
            _pointerLockForced = force;
            SetGameMenuTracking(false);
            PointerLockLogStatic($"enter raw input force={force}");
            return true;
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

        if (!NativeMouse.GetCursorPos(out _cursorSavePos) ||
            _cursorSavePos.X < rect.Left || _cursorSavePos.X >= rect.Right ||
            _cursorSavePos.Y < rect.Top || _cursorSavePos.Y >= rect.Bottom ||
            !NativeMouse.ClipCursorTo(ref rect)) return false;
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

        if (!CenterCursor(rect) || !NativeMouse.GetCursorPos(out var centered))
        {
            ExitPointerLock("panel center failed");
            return false;
        }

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
    private void ExitPointerLock(string reason, bool gameMenu = false)
    {
        _cursorHiddenTicks = 0;
        if (!gameMenu && _inGameMenu)
        {
            SetGameMenuTracking(false);
            _video?.SetPointerLock(false);
        }
        if (!_pointerLocked) return;

        _pointerLocked = false;
        _pointerLockForced = false;
        _awaitCenter = false;

        if (_childVideoCreated)
        {
            if (gameMenu && _video is not null)
            {
                _video.EnterGameMenu();
                SetGameMenuTracking(true);
            }
            else
            {
                _video?.SetPointerLock(false);
                SetGameMenuTracking(false);
            }
            ReleaseAllInput();
            PointerLockLogStatic($"exit raw input ({reason})");
            return;
        }
        NativeMouse.ClipCursorFree(IntPtr.Zero);
        var showCount = 0;
        for (var i = 0; i < _hideSteps; i++)
        {
            showCount = NativeMouse.ShowCursor(true);
        }
        _hideSteps = 0;

        if (IsStreamForeground()) NativeMouse.SetCursorPos(_cursorSavePos.X, _cursorSavePos.Y);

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

        // 备用 XAML 路径与原生键盘钩子使用相同的会话覆盖规则。
        if ((e.Key is Windows.System.VirtualKey.Q or Windows.System.VirtualKey.L or Windows.System.VirtualKey.A) &&
            NativeMouse.IsKeyDown(NativeMouse.VkControl) &&
            NativeMouse.IsKeyDown(NativeMouse.VkMenu) &&
            NativeMouse.IsKeyDown(NativeMouse.VkShift))
        {
            SetSessionCaptureMode(e.Key == Windows.System.VirtualKey.Q ? 2 : e.Key == Windows.System.VirtualKey.L ? 1 : 0);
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
        // 只抬起本会话确实转发过按下的键：重复抬起可能误松开主机上其它来源仍按住的键。
        if (_keysDown.Remove(vk))
        {
            _video.SendKey(vk, false);
        }

        e.Handled = true;
    }

    // 焦点一走就把指针解锁、把按下的键/键鼠都抬起来，别让主机那边卡键
    private void VideoPanel_LostFocus(object sender, RoutedEventArgs e)
    {
        ExitPointerLock("lost focus");
        // 未锁定指针时 ExitPointerLock 会直接返回（它不是输入释放入口），这里补一次；
        // 只抬起本会话已转发的按下，空集合不发送任何事件。
        ReleaseAllInput();
    }

    private void ApplyMouseOptions()
    {
        if (!_childVideoCreated || _video is not { } video)
        {
            return;
        }

        var swap = _settings.SwapMouseButtons;
        var reverse = _settings.ReverseScroll;
        var applied = video.SetMouseOptions(swap, reverse);
        if (_mouseOptionsLastSwap != swap || _mouseOptionsLastReverse != reverse || !applied)
        {
            ChildDiag($"mouseOptions: applied={applied} swapButtons={swap} reverseScroll={reverse} videoId={video.GetHashCode()}");
        }
        if (applied)
        {
            _mouseOptionsLastSwap = swap;
            _mouseOptionsLastReverse = reverse;
        }
    }

    private void SendMouseButton(int button, bool down)
    {
        if (_video is null)
        {
            return;
        }

        if (down)
        {
            if (_mouseButtonsDownAsSent.ContainsKey(button))
            {
                return; // 已按相同的物理键，不重复发送。
            }
            var hostButton = _settings.SwapMouseButtons && button is 1 or 3 ? 4 - button : button;
            _mouseButtonsDownAsSent[button] = hostButton;
            _video.SendMouseButton(hostButton, true);
            return;
        }

        if (!_mouseButtonsDownAsSent.Remove(button, out var sentButton))
        {
            return; // 用本次按下实际发送的主机键抬起，热切映射不会二次翻转或漏抬。
        }
        _video.SendMouseButton(sentButton, false);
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

        foreach (var button in _mouseButtonsDownAsSent.Values)
        {
            _video.SendMouseButton(button, false);
        }
        _mouseButtonsDownAsSent.Clear();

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
