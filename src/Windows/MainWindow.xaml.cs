using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.Graphics;
using Windows.UI;

namespace MoonlightWinUI;

/// <summary>
/// 启动器窗口：电脑卡片、配对、打开串流窗口。
/// 画面本身在 <see cref="StreamWindow"/> 里（每次连接新开一个窗口）。
/// </summary>
public sealed partial class MainWindow : Window
{
    private StreamWindow? _streamWindow;
    private bool _rumbleTestRunning;   // 设置页「测试手柄震动」进行中：与串流手柄层互斥（本地 SDL 短震）
    private bool _closeConfirmed;
    private long _splashShownMs;
    private RectInt32 _openTargetRect;
    private bool _openAnimating;
    private (string Host, bool Demo, int AppId, string? AppTitle, int HttpPortHint)? _pendingOpen;
    private string? _currentHost;
    private int _currentHostPort = 47984;
    private HostEntry? _currentHostEntry;   // 当前应用页对应的保存条目（异步回包用来防跨电脑串页）
    private int _hostPageGeneration;        // 应用页代次：进入/离开/换电脑都递增，作废在途请求
    private string? _lastNavTag;
    private List<HostEntry> _hosts = new();
    private readonly Dictionary<string, TextBlock> _statusLabels = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _discoveryGate = new();
    private CancellationTokenSource? _discoveryCts;
    private long _discoveryGeneration;
    private volatile bool _discoveryStopped;
    private bool _lanDiscoveryApplied;
    private int _lanDiscoveryInterfaces;
    private string _lanDiscoveryError = string.Empty;
    private List<LanDiscoveredHost> _discoveredLanHosts = new();
    private readonly StreamSettings _settings = StreamSettings.Load();

    /// <summary>主窗口实例（串流窗口要在这里弹错误提示）。</summary>
    public static MainWindow? Instance { get; private set; }

    /// <summary>主窗口的 HWND（任务栏进度条要挂在有任务栏按钮的窗口上）。</summary>
    public IntPtr TaskbarHwnd()
    {
        try
        {
            return WinRT.Interop.WindowNative.GetWindowHandle(this);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }
    private FrameworkElement? _activePage;
    private bool _settingsReady;
    private int _cardRowsRetries;   // 面板没生成时的有限重试次数
    private double _lastCardAvailable = -1;
    private int _lastCardRows = -1;
    private bool _cardRenderHooked;
    private bool _cardSizeDirty;
    private long _lastRunningCheckTick;

    private void RunningBadge_Loaded(object sender, RoutedEventArgs e)
    {
        var badge = (FrameworkElement)sender;
        void Update() => ToolTipService.SetToolTip(badge, Locale.T("主机正在运行这个应用"));
        void Detach(object source, RoutedEventArgs args)
        {
            LocalizedUi.LanguageChanged -= Update;
            badge.Unloaded -= Detach;
        }
        Update();
        LocalizedUi.LanguageChanged += Update;
        badge.Unloaded += Detach;
    }

    private readonly LanguageBindings _labels = new();
    private readonly LanguageBindings _pairedLabels = new();
    private readonly LanguageBindings _discoveredLabels = new();
    private string? _lastSettingsSummary;
    private void ChangeLanguage(object sender, SelectionChangedEventArgs args)
    {
        var index = LanguageBox.SelectedIndex;
        if (index < 0 || index == Locale.Choice) return;
        try { Locale.Save(index); }
        catch
        {
            LanguageBox.SelectedIndex = Locale.Choice;
            LanguageNotice.Text = Locale.T("无法保存语言设置。");
            LanguageNotice.Visibility = Visibility.Visible;
            return;
        }
        LanguageNotice.Visibility = Visibility.Collapsed;
        _labels.Refresh();
        _pairedLabels.Refresh();
        _discoveredLabels.Refresh();
        if (SettingsHost.Visibility == Visibility.Visible) Title = $"{Locale.T("设置")} - {App.ProductName}";
        if (ResolutionBox.Items.FirstOrDefault() is ComboBoxItem { Content: LanguageOption native }) native.Refresh();
        if (_lastSettingsSummary != null) SettingsStatusText.Text = $"已保存：{Locale.T(_lastSettingsSummary)}";
        ToolTipService.SetToolTip(PresetBarHint, PresetBarHint.Text);
        foreach (var item in HostPresetPicker.Items.OfType<ComboBoxItem>())
        {
            if (item.Content is LanguageOption defaults)
            {
                defaults.Refresh();
                ToolTipService.SetToolTip(item, BuildGlobalPresetToolTip());
            }
            else if (item.Tag is string id && _presetStore.Find(id) is { } preset)
                ToolTipService.SetToolTip(item, Locale.T("预设") + ": " + preset.Name + "\n" + LocalSummary(preset));
        }
        UpdateHostPresetToolTip();
        RefreshNavigationLanguage();
        _streamWindow?.RefreshLanguage();
        LocalizedUi.Refresh();
    }

    public MainWindow()
    {
        Instance = this;
        InitializeComponent();
        var system = new ComboBoxItem { Content = "跟随系统" };
        LanguageBox.Items.Add(system);
        foreach (var language in new[] { "简体中文", "English", "繁體中文", "日本語" })
            LanguageBox.Items.Add(new ComboBoxItem { Content = language });
        _labels.Apply(Content);
        _labels.Status(LanDiscoveryStatus, HostStatus, HostMessage, SettingsStatusText, SettingsPathText,
            FileTransferMaxText, HostScaleHint, TestDualSenseRumbleText, AboutVersionText, AboutUpdateStatus, PresetBarHint);
        LanguageBox.SelectedIndex = Locale.Choice;
        LanguageBox.SelectionChanged += ChangeLanguage;
        Closed += (_, _) => { _labels.Clear(); _pairedLabels.Clear(); _discoveredLabels.Clear(); };
        InitHostReorder();
        InitSettingsNavigation();
        RefreshHostPresetPicker(null);
        // 鼠标停在分类指示条（三列中的独立列）上滚轮也要能滚设置页：复用视口的同一个滚轮处理器。
        // 只在指示条自身绑定，外层不重复绑，避免一次滚轮被处理两次。
        SettingsCategoryRail.PointerWheelChanged += SettingsPage_PointerWheelChanged;

        Title = App.ProductName;
        TitleText.Text = AboutProductName.Text = App.ProductName;

        // WinUI 3 的关键能力：内容延伸进标题栏，但最小化/最大化/关闭仍由系统绘制
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        RootGrid.RequestedTheme = ElementTheme.Dark;
        try
        {
            var pngPath = System.IO.Path.Combine(AppContext.BaseDirectory, "app.png");
            if (System.IO.File.Exists(pngPath))
            {
                var splashSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(pngPath));
                TitleIcon.Source = splashSource;
                SplashIcon.Source = splashSource;

                RootGrid.Loaded += async (_, _) =>
                {
                    await Task.Delay(700);
                    var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                    {
                        To = 0,
                        Duration = new Duration(TimeSpan.FromMilliseconds(380)),
                    };
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, SplashOverlay);
                    Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
                    var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
                    sb.Children.Add(fade);
                    sb.Completed += (_, _) => SplashOverlay.Visibility = Visibility.Collapsed;
                    sb.Begin();
                };
                _splashShownMs = Environment.TickCount64;
            }
            else
            {
                SplashOverlay.Visibility = Visibility.Collapsed;
            }
        }
        catch { SplashOverlay.Visibility = Visibility.Collapsed; }

        RootGrid.Loaded += (_, _) => ApplyBackdrop(_settings.BackdropKind);   // 按设置恢复，别写死 Mica

        // 窗口重新激活时把当前页透明度归位：串流中切回主窗口时，
        // 之前被打断的淡入动画会让页面停在透明状态（看起来整页空白）。
        Activated += (_, _) => NormalizeActivePageOpacity();

        // 应用横向列表：只改视口边缘的光学叠加层，不改卡片自身的不透明度。
        AppScroll.ViewChanged += (_, _) => UpdateEdgeFade();
        AppScroll.SizeChanged += (_, _) => QueueAppCardSizeUpdate();
        HostPage.SizeChanged += (_, _) => QueueAppCardSizeUpdate();
        AppScroll.SizeChanged += (_, _) => UpdateEdgeFade();
        AppList.SizeChanged += (_, _) => QueueAppEdgeFade();
        HostPage.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (HostPage.Visibility == Visibility.Visible)
            {
                QueueAppEdgeFade();
            }
            else
            {
                try { DeactivateAppEdgeOptics(); } catch { }
            }
        });

        // 任务栏/窗口图标：输出目录里的原版 moonlight 图标
        try
        {
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (System.IO.File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
        }
        catch { }

        // 串流中关闭主窗口 = 退出串流，先确认一下
        AppWindow.Closing += MainWindow_Closing;

        // AppWindow.Resize 收的是物理像素；尺寸/位置必须在第一次显示前就定好。
        // 之前放在 RootGrid.Loaded 里：窗口先以 WinUI 默认尺寸出现，几百毫秒后再 Resize，
        // 看起来就是"打开时跳一下/卡一下"。这里直接 MoveAndResize，并记下目标矩形做展开动画。
        InitOpenGeometry();

        _hosts = HostStore.Load();
        LogDiag($"设置加载：res={_settings.Width}x{_settings.Height} fps={_settings.Fps} bitrate={_settings.BitrateKbps} codec={_settings.Codec} file={StreamSettings.FilePath}");

        // 卡片和设置控件放到首帧之后再做：窗口一出现就能画 splash，
        // 主界面在遮罩后面准备，避免"黑窗几百毫秒"。
        RootGrid.Loaded += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    BuildDeviceCards();
                    InitSettingsControls();
                    StartLanDiscovery();
                    InitSettingsSmoothScroll();
                    // NumberBox 只在 Enter/失焦提交，补一个文本变化即落盘的兜底
                    BitrateBox.RegisterPropertyChangedCallback(NumberBox.TextProperty, BitrateBox_TextPropertyChanged);
                }
                catch (Exception ex)
                {
                    LogDiag($"首帧后初始化失败：{ex.Message}");
                }
            });
        };

        // 无头配对：ML_PAIR=<host> 启动即配对，结束后自动退出（方便脚本/批处理）
        var pairHost = Environment.GetEnvironmentVariable("ML_PAIR");
        if (!string.IsNullOrWhiteSpace(pairHost))
        {
            _ = RunHeadlessPairingAsync(pairHost.Trim());
        }

        // 自检：ML_TLS_TEST=<host> 只验「客户端证书 + HTTPS」这一段
        var tlsHost = Environment.GetEnvironmentVariable("ML_TLS_TEST");
        if (!string.IsNullOrWhiteSpace(tlsHost))
        {
            _ = RunTlsProbeAsync(tlsHost.Trim());
        }

        // 无头连接：ML_AUTOSTART=<host> 启动即开串流窗口（=demo 则演示流）
        var autoHost = Environment.GetEnvironmentVariable("ML_AUTOSTART");
        if (!string.IsNullOrWhiteSpace(autoHost))
        {
            var target = autoHost.Trim();
            RootGrid.Loaded += (_, _) =>
                OpenStreamWindow(target, demo: string.Equals(target, "demo", StringComparison.OrdinalIgnoreCase));
        }

        // 关主窗口时把串流窗口一起收掉，别留一个孤儿窗口占着主机会话
        // 回到主窗口（串流结束、切回前台）时轻量刷新"运行中"标记：
        // 只改 AppEntry.IsRunning，不重建列表，不会闪。
        Activated += async (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) { return; }
            if (HostPage.Visibility != Visibility.Visible) { return; }
            if (_currentHost is not { } host) { return; }
            if (Environment.TickCount64 - _lastRunningCheckTick < 2000) { return; }

            try { await RefreshRunningFlagsAsync(host); } catch { }
        };
        Closed += (_, _) =>
        {
            _discoveryStopped = true;
            _mainWindowClosed = true;
            DisposeAppEdgeOptics();
            StopSettingsScroll("closed");   // 关闭：卸载唯一的 Rendering 回调，不留悬空驱动
            CancelLanDiscovery();
            var stream = _streamWindow;
            _streamWindow = null;

            try { stream?.Close(); } catch { }

            // 主窗口关掉就是退出。WinUI 3 只要还有活窗口（比如隐藏过的控制面板）就不会
            // 结束进程，表现为任务管理器里留一个没有界面的后台程序，这里显式退出兜底。
            // 再挂一个 5 秒看门狗：万一原生会话收尾（LiStopConnection）卡住，
            // 直接强制结束，绝不留后台残留。
            var watchdog = new System.Threading.Thread(() =>
            {
                System.Threading.Thread.Sleep(5000);
                Environment.Exit(0);
            })
            { IsBackground = true, Name = "exit-watchdog" };
            watchdog.Start();

            Application.Current.Exit();
        };
    }

    // ---------------- 窗口打开几何 / 动画 ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter,
                                            int x, int y, int cx, int cy, uint flags);

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    private RectInt32 _openStartRect;

    /// <summary>窗口第一次显示前就定好目标尺寸和位置（居中，按工作区留边）。</summary>
    private void InitOpenGeometry()
    {
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = area.WorkArea;
            var w = Math.Min(1500, Math.Max(640, work.Width - 80));
            var h = Math.Min(900, Math.Max(480, work.Height - 80));
            _openTargetRect = new RectInt32(
                work.X + (work.Width - w) / 2,
                work.Y + (work.Height - h) / 2,
                w,
                h);
            // 不再用 94% 起点：逐帧 SetWindowPos/MoveAndResize 会让窗口
            // 每帧重排一次，看起来像"整个窗口消失又重新出现"。
            _openStartRect = _openTargetRect;

            // 先以 94% 尺寸出现，Loaded 后再展开到 100%（类似 Microsoft Store 的窗口展开）
            ApplyRectNow(_openStartRect);
            RootGrid.Loaded += (_, _) => StartOpenAnimation();
            LogDiag($"open geometry: target={w}x{h}@{_openTargetRect.X},{_openTargetRect.Y} work={work.Width}x{work.Height}");
        }
        catch (Exception ex)
        {
            LogDiag($"InitOpenGeometry failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 在 Activate 之前再压一次几何。只调 AppWindow.MoveAndResize 时，窗口第一次
    /// ShowWindow 仍会用 WinUI 缓存的默认矩形（实测会出现一个比主窗口大的黑窗闪一下），
    /// 所以这里同时用 SetWindowPos 直接改 HWND。
    /// </summary>
    public void PrepareBeforeShow()
    {
        if (_openStartRect.Width > 0 && _openStartRect.Height > 0)
        {
            ApplyRectNow(_openStartRect);
        }
    }

    private void ApplyRectNow(RectInt32 r)
    {
        try
        {
            AppWindow.MoveAndResize(r);
        }
        catch (Exception ex)
        {
            LogDiag($"AppWindow.MoveAndResize failed: {ex.Message}");
        }

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
                             SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
            }
        }
        catch (Exception ex)
        {
            LogDiag($"SetWindowPos failed: {ex.Message}");
        }
    }

    private void LogActualRect(string tag)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var r))
            {
                LogDiag($"{tag}: hwnd rect={r.Right - r.Left}x{r.Bottom - r.Top}@{r.Left},{r.Top}");
            }
        }
        catch { }
    }

    private static RectInt32 ScaleRect(RectInt32 r, double scale)
    {
        var w = Math.Max(240, (int)Math.Round(r.Width * scale));
        var h = Math.Max(180, (int)Math.Round(r.Height * scale));
        return new RectInt32(r.X + (r.Width - w) / 2, r.Y + (r.Height - h) / 2, w, h);
    }

    private static int LerpInt(int a, int b, double t) => (int)Math.Round(a + (b - a) * t);

    /// <summary>
    /// 打开动画：逐帧 MoveAndResize 在 WinUI 3 上会引发整窗重排（视觉上是"闪一下/消失再出现"），
    /// 这里改成一次性收敛到目标矩形。要恢复展开效果时再把 <see cref="_openAnimating"/> 那段打开。
    /// </summary>
    private void StartOpenAnimation()
    {
        if (_openAnimating)
        {
            return;
        }
        _openAnimating = true;
        LogActualRect("open animation start");
        ApplyRectNow(_openTargetRect);
        LogDiag("open animation done（一次性定位，无逐帧动画）");
        return;
#pragma warning disable CS0162
        // ---- 以下为旧的 94% → 100% 逐帧展开实现，保留备查 ----
        {

        var start = _openStartRect;
        var target = _openTargetRect;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        const double durationMs = 200;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(15);
        timer.Tick += (_, _) =>
        {
            try
            {
                double t = Math.Min(1.0, watch.Elapsed.TotalMilliseconds / durationMs);
                double e = 1.0 - Math.Pow(1.0 - t, 3);
                var rect = new RectInt32(
                    LerpInt(start.X, target.X, e),
                    LerpInt(start.Y, target.Y, e),
                    LerpInt(start.Width, target.Width, e),
                    LerpInt(start.Height, target.Height, e));
                ApplyRectNow(rect);

                if (t >= 1.0)
                {
                    timer.Stop();
                    ApplyRectNow(target);
                    LogDiag("open animation done");
                }
            }
            catch (Exception ex)
            {
                timer.Stop();
                try { ApplyRectNow(target); } catch { }
                LogDiag($"open animation failed: {ex.Message}");
            }
        };
        timer.Start();
        }
#pragma warning restore CS0162
    }

    // ---------------- 设备卡片 ----------------

    private void BuildDeviceCards()
    {
        // 数据源是内存里的 _hosts（构造时 Load 过一次）。
        // 这里**不能**再 HostStore.Load()：保存失败时会把刚删掉的电脑从旧文件里读回来，
        // 表现为"删除电脑闪一下又出现"。
        DeviceList.Items.Clear();
        _pairedLabels.Clear();
        _statusLabels.Clear();

        foreach (var host in _hosts)
        {
            var card = BuildCard(host, "检测中…", out var statusText);
            DeviceList.Items.Add(card);
            _pairedLabels.Status(statusText);
            _statusLabels[HostKey(host)] = statusText;
        }

        _ = RefreshHostStatusAsync();
        RefreshDiscoveredHostCards();
    }

    /// <summary>在线状态的键：同 IP 不同端口是不同机器，不能用地址单独当键。</summary>
    private static string HostKey(HostEntry host) => $"{host.Address}:{host.Port}";

    /// <summary>
    /// 统一的 56×56 PC 图标（中性灰底 + 白色显示器字形，FontSize=26）。
    /// 未配对（locked=true）：在同一个 56×56 底板内，把白色锁标（FontIcon E72E）直接盖在显示器图形上方——
    /// 两者同为 FontSize=26、同中心、同一格叠放，不偏移、不缩小、不使用小圆底或角标；
    /// 底层显示器图形降到约 0.3 透明度，前景锁保持白色清晰可见。已配对（locked=false）的图标保持不变。
    /// 锁层不参与命中测试，不挡整卡点击。
    /// </summary>
    private static FrameworkElement BuildDeviceIcon(bool locked)
    {
        // 同一格（56×56）叠放显示器与锁：两者都在格子中心，FontSize 均为 26
        var glyphs = new Grid
        {
            Width = 56,
            Height = 56,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // 底层显示器字形；未配对时降到 0.3 透明度，让上层白色锁更清晰
        glyphs.Children.Add(new FontIcon
        {
            Glyph = "\uE7F4",     // 统一用 PC 图标，底色区分设备
            FontSize = 26,
            Foreground = new SolidColorBrush(Colors.White),
            Opacity = locked ? 0.3 : 1.0,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        });

        if (locked)
        {
            // 前景白色锁：等大（FontSize=26）、同中心、叠在显示器上方，不缩小、不偏移、不加圆底/角标
            glyphs.Children.Add(new FontIcon
            {
                Glyph = "\uE72E",     // Lock：未配对标记
                FontSize = 26,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            });
        }

        return new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(12),
            // 统一灰色底（微软商店那种中性配色），靠图标本身区分
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 58, 58, 58)),
            Child = glyphs,
        };
    }

    private FrameworkElement BuildCard(HostEntry host, string status, out TextBlock statusText)
    {
        // 已保存卡片（已配对，包括离线）统一无锁标
        var icon = BuildDeviceIcon(locked: false);

        statusText = new TextBlock
        {
            Text = status,
            FontSize = 12,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var texts = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        texts.Children.Add(new TextBlock
        {
            Text = host.DisplayName,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        texts.Children.Add(statusText);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(icon);
        row.Children.Add(texts);

        var card = new Border
        {
            Height = 96,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = row
        };
        card.Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
        card.BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];

        // 整张卡片可点：进主机详情页，读 /applist（Tag 带整条记录，端口/显示名都在里面）
        // slot 固定尺寸（卡片 ×1.05），卡片在里面整体缩放，命中层不缩放。
        var slot = FluentCard.CreateSlot(card, DeviceList.Items.Count);
        slot.Tag = host;
        EnableHostReorder(slot);
        slot.Tapped += DeviceCard_Tapped;
        slot.RightTapped += DeviceCard_RightTapped;
        return slot;
    }

    // ---------------- 主动局域网发现（mDNS） ----------------

    /// <summary>进入电脑页时自动查询，右上角「刷新」也走这里（重试已整合）；新查询会取消旧查询，旧结果不覆盖界面。</summary>
    private void StartLanDiscovery()
    {
        if (_discoveryStopped || ComputersPage.Visibility != Visibility.Visible)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        long generation;
        lock (_discoveryGate)
        {
            previous = _discoveryCts;
            _discoveryCts = cts;
            generation = ++_discoveryGeneration;
        }
        if (previous is not null)
        {
            // 引用已被替换：由启动新扫描的一方取消并释放旧 CTS，旧任务 finally 不再碰它。
            previous.Cancel();
            previous.Dispose();
        }
        LanDiscoveryRing.IsActive = true;
        LanDiscoveryStatus.Text = "正在搜索局域网设备…";
        LogDiag("lan-discovery: start active query (_nvstream/_moonlight)");
        _ = RunLanDiscoveryAsync(cts, generation, DispatcherQueue);
    }

    private async Task RunLanDiscoveryAsync(
        CancellationTokenSource cts,
        long generation,
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        LanDiscoveryResult? result = null;
        var canceled = false;
        try
        {
            result = await LanDiscovery.DiscoverAsync(
                TimeSpan.FromMilliseconds(2500),
                message => LogDiag("lan-discovery: " + message),
                cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            result = new LanDiscoveryResult(Array.Empty<LanDiscoveredHost>(), 0, 0, 0,
                $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // CTS 在这里同步收尾，不依赖 UI 队列还能接收回调；generation 负责拒绝迟到结果。
            lock (_discoveryGate)
            {
                if (ReferenceEquals(_discoveryCts, cts))
                {
                    _discoveryCts = null;
                    cts.Dispose();   // 仍持有引用才由本任务释放；已被替换的旧 CTS 由取消方释放。
                }
            }
        }

        if (canceled || result is null || _discoveryStopped)
        {
            return;
        }

        // 队列对象在 UI 线程捕获后传入；窗口退出导致 TryEnqueue 失败也不影响上方 finally 已完成的释放。
        dispatcher.TryEnqueue(() => ApplyLanDiscoveryResult(generation, result));
    }

    private void ApplyLanDiscoveryResult(long generation, LanDiscoveryResult result)
    {
        if (_discoveryStopped || generation != _discoveryGeneration)
        {
            return;
        }

        LanDiscoveryRing.IsActive = false;
        _lanDiscoveryApplied = true;
        _lanDiscoveryInterfaces = result.InterfaceCount;
        _lanDiscoveryError = result.Error;
        _discoveredLanHosts = result.Hosts.ToList();
        var (unpairedCount, sameNameCount, hiddenKnownCount) = RefreshDiscoveredHostCards();

        LogDiag($"lan-discovery: done interfaces={result.InterfaceCount} packets={result.PacketsReceived} " +
                $"queriesSent={result.QueriesSent} hosts={result.Hosts.Count} unpaired={unpairedCount} sameName={sameNameCount} " +
                $"alreadyAtAddress={hiddenKnownCount} error={result.Error}");
    }

    private void CancelLanDiscovery()
    {
        CancellationTokenSource? cts;
        lock (_discoveryGate)
        {
            _discoveryGeneration++;
            cts = _discoveryCts;
            _discoveryCts = null;
        }
        cts?.Cancel();
        cts?.Dispose();
        LanDiscoveryRing.IsActive = false;
    }

    /// <summary>
    /// 按当前已配对列表重新过滤已经拿到的发现快照，并把发现卡片追加到 DeviceList 末尾（已保存卡片之后）。
    /// 配对成功 / 删除电脑 / 移除备选地址后不需要重新发网络请求，直接调用本方法即可。
    /// 只替换发现卡片（Tag 为 LanDiscoveredHost）：已保存卡片、在线状态标签、正在进行的在线探测都不受影响
    /// （不 Clear 整个 DeviceList、不重建已保存卡片、不调用 RefreshHostStatusAsync）。
    /// 去重只按「地址 + 端口」（含已保存电脑的主地址与备选地址）；同名不代表同一台：
    /// 同名新地址仍显示为带锁的未配对卡片并提示「待验证」，点击仍走 StartPairingAsync 预填，不自动写入。
    /// </summary>
    private (int UnpairedCount, int SameNameCount, int HiddenKnownCount) RefreshDiscoveredHostCards()
    {
        _discoveredLabels.Clear();
        // 只移除上一次异步/同步添加的发现卡片，保留已保存卡片及其状态标签
        for (var i = DeviceList.Items.Count - 1; i >= 0; i--)
        {
            if (DeviceList.Items[i] is FrameworkElement { Tag: LanDiscoveredHost })
            {
                DeviceList.Items.RemoveAt(i);
            }
        }

        var unpairedCount = 0;
        var sameNameCount = 0;
        var hiddenKnownCount = 0;
        if (!_lanDiscoveryApplied)
        {
            return (0, 0, 0);
        }

        foreach (var host in _discoveredLanHosts)
        {
            var endpoint = host.HttpPort == 47989 ? host.Address : $"{host.Address}:{host.HttpPort}";
            // 仅按地址 + 端口去重（含备选地址）；同名不参与去重
            if (_hosts.Any(h => h.Port == host.HttpPort &&
                                h.AllAddresses.Any(a => string.Equals(a, host.Address, StringComparison.OrdinalIgnoreCase))))
            {
                hiddenKnownCount++;
                continue;
            }

            // 同名只用于「待验证」提示：不标已配对，不改变其带锁的发现卡片身份；
            // 点击仍走 StartPairingAsync(host.Address, host.HttpPort) 预填，由用户完成 PIN 配对后才写入。
            var knownName = IsKnownLanName(host);
            var status = knownName
                ? "待验证 · 与已配对电脑同名"
                : $"未配对 · {endpoint} · 点击配对";
            unpairedCount++;
            if (knownName)
            {
                sameNameCount++;
            }

            DeviceList.Items.Add(BuildDiscoveredCard(host, status, DeviceList.Items.Count));
            LogDiag($"lan-discovery: host {host.DisplayName} {endpoint} hostname={host.HostName} " +
                    $"instance={host.InstanceName} knownName={knownName} locked=true");
        }

        if (_lanDiscoveryError.Length > 0 && _discoveredLanHosts.Count == 0)
        {
            LanDiscoveryStatus.Text = _lanDiscoveryError;
        }
        else if (unpairedCount == 0)
        {
            LanDiscoveryStatus.Text = hiddenKnownCount > 0
                ? $"已发现 {hiddenKnownCount} 台已配对设备"
                : $"未发现待配对设备 · {_lanDiscoveryInterfaces} 个接口";
        }
        else
        {
            LanDiscoveryStatus.Text = $"发现 {unpairedCount} 台未配对设备" +
                                      (sameNameCount > 0 ? $" · {sameNameCount} 台同名待验证" : string.Empty);
        }

        return (unpairedCount, sameNameCount, hiddenKnownCount);
    }

    /// <summary>发现项的电脑名是否与某个已保存条目同名（仅用于「待验证」提示，绝不据此标成已配对或去重）。</summary>
    private bool IsKnownLanName(LanDiscoveredHost host)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddName(string? value)
        {
            var name = (value ?? string.Empty).Trim().TrimEnd('.');
            if (name.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^6];
            }

            if (name.Length > 0)
            {
                names.Add(name);
            }
        }

        AddName(host.DisplayName);
        AddName(host.HostName);
        return _hosts.Any(h => h.Port == host.HttpPort &&
                               (names.Contains(NormalizeLanMachineName(h.Name)) ||
                                names.Contains(NormalizeLanMachineName(h.DisplayName))));
    }

    private static string NormalizeLanMachineName(string? value)
    {
        var name = (value ?? string.Empty).Trim().TrimEnd('.');
        return name.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? name[..^6] : name;
    }

    /// <summary>
    /// 局域网发现的未配对电脑卡片：与已保存卡片同一尺寸、同一套 PC 图标（BuildDeviceIcon(locked:true)，
    /// 即在显示器图形上方叠等大的白色锁标）；去掉旧版右侧的加号（+），整卡点击仍走
    /// <see cref="DiscoveredCard_Tapped"/> → StartPairingAsync 预填地址与端口，不自动写入。
    /// </summary>
    private FrameworkElement BuildDiscoveredCard(LanDiscoveredHost host, string status, int index)
    {
        // 发现卡片一律带锁标（未配对）；同名新地址同样只是待验证，不标已配对
        var icon = BuildDeviceIcon(locked: true);

        var texts = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(16, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        texts.Children.Add(new TextBlock
        {
            Text = host.DisplayName,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        texts.Children.Add(new TextBlock
        {
            Text = status,
            FontSize = 12,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        // 只保留图标 + 文字两列；原右侧「加号」不再显示（未配对含义由叠在 PC 图标上的锁标表达）
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(icon);
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        var card = new Border
        {
            Height = 96,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = row,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        };

        var slot = FluentCard.CreateSlot(card, index);
        slot.Tag = host;
        slot.Tapped += DiscoveredCard_Tapped;
        _discoveredLabels.Status((TextBlock)texts.Children[1]);
        _discoveredLabels.Bind($"未配对：点击配对 {host.DisplayName}（{host.Address}:{host.HttpPort}）",
            value => ToolTipService.SetToolTip(slot, value));
        _discoveredLabels.Bind($"未配对电脑 {host.DisplayName}，{host.Address}，端口 {host.HttpPort}，点击配对",
            value => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slot, value));
        return slot;
    }

    private void DiscoveredCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LanDiscoveredHost host })
        {
            _ = StartPairingAsync(host.Address, host.HttpPort);
        }
    }

    /// <summary>
    /// 电脑页的「刷新」按钮：重新探测所有已保存主机的在线状态，并重新搜索局域网设备（发现重试整合到这里）。
    /// 发现结果到达后只替换发现卡片（RefreshDiscoveredHostCards）；不重建已保存卡片、不动其状态标签、不重启在线探测。
    /// </summary>
    private async void RefreshHostsButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshHostsButton.IsEnabled = false;
        HostsProbeRing.IsActive = true;
        StartLanDiscovery();   // 新扫描会取消旧扫描；旧结果因 generation 不匹配被丢弃

        try
        {
            await RefreshHostStatusAsync();
        }
        catch
        {
            // 探测本身是尽力而为，异常不冒泡到 UI
        }
        finally
        {
            HostsProbeRing.IsActive = false;
            RefreshHostsButton.IsEnabled = true;
        }
    }

    /// <summary>在线状态是真探测：按 Address → 备选地址依次 TCP 连 HTTP 端口（默认 47989），1.2s 超时。</summary>
    private async Task RefreshHostStatusAsync()
    {
        var snapshot = _hosts.ToList();
        if (snapshot.Count == 0)
        {
            return;
        }

        var probes = snapshot.Select(h => ProbeHostEntryAsync(h)).ToArray();
        var results = await Task.WhenAll(probes);

        DispatcherQueue.TryEnqueue(() =>
        {
            for (var i = 0; i < snapshot.Count && i < results.Length; i++)
            {
                var host = snapshot[i];
                if (!_statusLabels.TryGetValue(HostKey(host), out var label))
                {
                    continue;
                }

                var reachable = results[i];
                if (string.IsNullOrWhiteSpace(reachable))
                {
                    label.Text = "离线";
                    continue;
                }

                // 非默认端口要显示出来：同 IP 多台机器光看地址分不清。
                // 走的是备选地址（换 IP / 域名）时也标出来，用户能知道实际连的是哪个。
                var addr = host.Port == 47989 ? reachable : $"{reachable}:{host.Port}";
                var onPrimary = string.Equals(reachable, host.Address, StringComparison.OrdinalIgnoreCase);
                label.Text = onPrimary
                    ? (string.Equals(host.DisplayName, host.Address, StringComparison.OrdinalIgnoreCase)
                        ? (host.Port == 47989 ? "在线" : $"在线 · {addr}")
                        : $"在线 · {addr}")
                    : $"在线 · {addr}";
            }
        });
    }

    /// <summary>
    /// 同一台电脑可能有多个地址（换了 IP、又加了域名）：**并行**探测 Address + AltAddresses，
    /// 返回第一个可达的（谁先应答用谁，旧地址失效不会让用户多等超时）；全不通返回 null。
    /// </summary>
    private static async Task<string?> ProbeHostEntryAsync(HostEntry host, int timeoutMs = 1200)
    {
        var addresses = host.AllAddresses;
        if (addresses.Count == 0)
        {
            return null;
        }

        var byTask = new Dictionary<Task<bool>, string>();
        var pending = new List<Task<bool>>(addresses.Count);
        foreach (var address in addresses)
        {
            var probe = ProbeHostAsync(address, host.Port, timeoutMs);
            byTask[probe] = address;
            pending.Add(probe);
        }

        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            if (await done.ConfigureAwait(false))
            {
                return byTask[done];
            }
        }

        return null;
    }

    private static async Task<bool> ProbeHostAsync(string host, int port = 47989, int timeoutMs = 1200)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(host, port);
            var finished = await Task.WhenAny(connect, Task.Delay(timeoutMs)).ConfigureAwait(false);
            return finished == connect && client.Connected;
        }
        catch
        {
            return false;
        }
    }
    /// <summary>应用卡片：套用和电脑卡片一样的磁贴动画（按顺序错开进场）。</summary>
    private void AppCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border card)
        {
            var index = AppList.Items.IndexOf(card.DataContext);
            FluentCard.AttachInPlace(card, index > 0 ? index : 0);
        }

        // 面板此时一定生成了：把「应用卡片行数」应用上去（之前排队重试都跑在布局之前，等于没生效）
        ApplyAppCardRows();
    }
    private void DeviceCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: HostEntry host } element)
        {
            return;
        }

        var menu = new MenuFlyout();

        var details = new MenuFlyoutItem { Text = "查看详情" };
        details.Click += async (_, _) => await ShowHostDetailsAsync(host);
        menu.Items.Add(details);

        var wol = new MenuFlyoutItem { Text = "远程唤醒（WOL）" };
        wol.Click += async (_, _) => await WakeHostAsync(host);
        menu.Items.Add(wol);

        menu.Items.Add(new MenuFlyoutSeparator());

        var remove = new MenuFlyoutItem { Text = "删除电脑" };
        remove.Click += async (_, _) => await RemoveHostAsync(host);
        menu.Items.Add(remove);

        LocalizedUi.Menu(menu);
        menu.ShowAt(element, new FlyoutShowOptions { Position = e.GetPosition(element) });
        e.Handled = true;
    }

    private async Task ShowHostDetailsAsync(HostEntry host)
    {
        // 弹窗前不能做任何网络请求：MAC 未记录时要等 /serverinfo（最长 2500ms 超时），
        // 主机离线/慢的时候用户点「查看详情」要等两三秒窗口才出现。
        // 改成先把窗口弹出来（MAC 显示“查询中…”），后台补查到再刷新那一行。
        var stack = new StackPanel { Spacing = 10, MinWidth = 320 };

        var macText = new TextBlock
        {
            Text = BuildMacLine(host, macPending: !HostApi.IsValidMac(host.Mac)),
            TextWrapping = TextWrapping.Wrap,
        };

        var addressPanel = new StackPanel { Spacing = 4 };
        var addressHint = new TextBlock
        {
            Text = "地址（每个一行，可移除；移除后不会再用于连接）",
            Opacity = 0.72,
            FontSize = 12,
        };

        stack.Children.Add(new TextBlock { Text = $"名称：{host.DisplayName}", TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = $"HTTP 端口：{host.Port}" });
        stack.Children.Add(new TextBlock { Text = $"HTTPS 端口：{host.HttpsPort}" });
        stack.Children.Add(macText);
        stack.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Colors.White), Opacity = 0.08, Margin = new Thickness(0, 2, 0, 2) });
        stack.Children.Add(addressHint);
        stack.Children.Add(addressPanel);

        void RebuildAddressRows()
        {
            addressPanel.Children.Clear();
            var addresses = host.AllAddresses;

            foreach (var address in addresses)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var isPrimary = string.Equals(address, host.Address, StringComparison.OrdinalIgnoreCase);

                var label = new TextBlock
                {
                    Text = isPrimary ? $"{address}（主地址）" : address,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(label, 0);
                row.Children.Add(label);

                var remove = new Button
                {
                    Content = "移除",
                    FontSize = 12,
                    Padding = new Thickness(10, 2, 10, 2),
                    // 至少保留一个地址，否则这台电脑就没法连了
                    IsEnabled = addresses.Count > 1,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var target = address;
                remove.Click += (_, _) =>
                {
                    RemoveHostAddress(host, target);
                    HostStore.Save(_hosts);
                    LogDiag($"电脑详情：移除地址 {target}（{host.DisplayName}），剩余={string.Join(",", host.AllAddresses)}");

                    // 删掉的正好是详情页正在用的那条：把当前地址切到新的主地址
                    if (string.Equals(_currentHost, target, StringComparison.OrdinalIgnoreCase))
                    {
                        _currentHost = host.Address;
                    }

                    RebuildAddressRows();
                    RefreshDiscoveredHostCards();
                };

                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                addressPanel.Children.Add(row);
            }
        }

        RebuildAddressRows();

        var dialog = new ContentDialog
        {
            Title = "电脑详情",
            Content = new ScrollViewer { Content = stack, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = "关闭",
            XamlRoot = RootGrid.XamlRoot,
        };

        if (!HostApi.IsValidMac(host.Mac))
        {
            // 后台补查：必须按「多地址里真正可达的那条」查，否则换过 IP/加了域名的主机
            // 一直查不到（host.Address 可能已经不可达）→ 界面永远停在“查询中…”。
            // 查不到也要回写“未记录”，不能一直挂着。
            _ = Task.Run(async () =>
            {
                string? mac = null;
                try
                {
                    var reachable = await ProbeHostEntryAsync(host, 1500).ConfigureAwait(false) ?? host.Address;
                    mac = await HostApi.GetMacAsync(reachable, host.Port).ConfigureAwait(false);
                    LogDiag($"电脑详情：MAC 查询 address={reachable} mac={(string.IsNullOrWhiteSpace(mac) ? "null" : mac)}");
                }
                catch (Exception ex)
                {
                    LogDiag($"电脑详情：MAC 查询异常 {ex.GetType().Name}: {ex.Message}");
                }

                if (!string.IsNullOrWhiteSpace(mac))
                {
                    host.Mac = mac;
                    HostStore.Save(_hosts);
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        macText.Text = BuildMacLine(host, macPending: false);
                    }
                    catch
                    {
                        // 窗口已经关了：忽略
                    }
                });
            });
        }

        await dialog.ShowLocalizedAsync();
    }

    /// <summary>
    /// 从这台电脑上移除一个地址。删的是主地址时，把第一个备选提升为主地址；
    /// 只剩一个地址时不允许删（返回 false）。
    /// 连接/探测都走 <see cref="HostEntry.AllAddresses"/>，所以删除后立即不再使用它。
    /// </summary>
    private static bool RemoveHostAddress(HostEntry host, string address)
    {
        if (string.Equals(host.Address, address, StringComparison.OrdinalIgnoreCase))
        {
            var next = host.AltAddresses?.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(next))
            {
                return false;
            }

            host.AltAddresses!.RemoveAll(a => string.Equals(a, next, StringComparison.OrdinalIgnoreCase));
            host.Address = next;
            return true;
        }

        var removed = host.AltAddresses?.RemoveAll(a => string.Equals(a, address, StringComparison.OrdinalIgnoreCase)) ?? 0;
        return removed > 0;
    }

    private static string BuildMacLine(HostEntry host, bool macPending)
    {
        // 全 0 / 全 FF 的 MAC 视为无效（Sunshine 拿不到网卡 MAC 时会返回全 0）
        var mac = HostApi.IsValidMac(host.Mac)
            ? host.Mac
            : (macPending ? "（查询中…）" : "（主机未提供）");

        return $"MAC：{mac}";
    }

    private async Task WakeHostAsync(HostEntry host)
    {
        var mac = HostApi.IsValidMac(host.Mac) ? host.Mac : string.Empty;
        if (!HostApi.IsValidMac(mac))
        {
            var reachable = await ProbeHostEntryAsync(host, 1500) ?? host.Address;
            mac = await HostApi.GetMacAsync(reachable, host.Port) ?? string.Empty;
            if (HostApi.IsValidMac(mac))
            {
                host.Mac = mac;
                HostStore.Save(_hosts);
            }
        }

        if (!HostApi.IsValidMac(mac))
        {
            await new ContentDialog
            {
                Title = "远程唤醒",
                Content = new TextBlock { Text = "没有记录这台电脑的 MAC 地址，无法发送唤醒包。先连一次（或主机在线时查看详情）再试。", TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "好",
                XamlRoot = RootGrid.XamlRoot,
            }.ShowLocalizedAsync();
            return;
        }

        var ok = WakeOnLan.Send(mac);
        await new ContentDialog
        {
            Title = "远程唤醒",
            Content = new TextBlock { Text = ok ? $"已向 {mac} 发送魔术包。" : "发送失败，请检查网络/防火墙。", TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "好",
            XamlRoot = RootGrid.XamlRoot,
        }.ShowLocalizedAsync();
    }

    private async Task RemoveHostAsync(HostEntry host)
    {
        var dialog = new ContentDialog
        {
            Title = "删除电脑",
            Content = new TextBlock { Text = $"确定删除「{host.DisplayName}」吗？只删除本地这台电脑的记录，不影响主机；本机共享的配对证书和其他已配对电脑都不受影响。", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
        };

        if (await dialog.ShowLocalizedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _hosts.Remove(host);
        HostStore.Save(_hosts);
        if (ReferenceEquals(_currentHostEntry, host))
        {
            // 删除的正是应用页正在看的电脑：清掉它对应的预设下拉，不能继续写旧条目
            ClearHostPageContext();
        }
        BuildDeviceCards();

        // 只删本地这台电脑的记录。客户端证书、私钥、uniqueid 是所有主机共用的配对身份，
        // 这里绝不能删：删掉会让其他已配对主机全部变成"未配对"，也逼着每台主机重新走 PIN。
        PairingLog($"删除电脑记录：{host.Address}:{host.Port}（{host.DisplayName}），共享配对身份保留");
    }

    private void DeviceCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: HostEntry host })
        {
            _ = ShowHostPageAsync(host);
        }
    }

    // ---------------- 主机详情页（应用列表） ----------------

    private async Task ShowHostPageAsync(HostEntry host)
    {
        var generation = ++_hostPageGeneration;
        _currentHostEntry = host;
        _currentHost = host.Address;
        _currentHostPort = host.HttpsPort;
        SettingsHost.Visibility = Visibility.Collapsed;
        SwitchPage(ComputersPage, HostPage);
        RefreshHostPresetPicker(host);
        HostTitle.Text = host.DisplayName;
        HostStatus.Text = "正在连接…";
        HostMessage.Text = string.Empty;
        AppList.ItemsSource = null;

        // 同一台电脑可能登记了多个地址（换 IP、又加了域名）：用第一个可达的那条去连
        var reachable = await ProbeHostEntryAsync(host, 1500) ?? host.Address;
        // 探测期间用户可能已经返回或切到另一台电脑（含同地址不同端口）：旧结果不能再写当前页
        if (generation != _hostPageGeneration || !ReferenceEquals(_currentHostEntry, host))
        {
            LogDiag($"ShowHostPageAsync: 丢弃过期探测 {host.Address}:{host.Port} gen={generation} current={_hostPageGeneration}");
            return;
        }

        if (!string.Equals(reachable, host.Address, StringComparison.OrdinalIgnoreCase))
        {
            LogDiag($"host 多地址：{host.Address} 不在线，改用 {reachable}（{host.DisplayName}）");
        }

        _currentHost = reachable;
        await LoadAppsAsync(reachable, host.HttpsPort);

        // 用户可能已经切走（加载期间）——别把状态写回别的主机
        if (generation != _hostPageGeneration ||
            !ReferenceEquals(_currentHostEntry, host) ||
            !string.Equals(_currentHost, reachable, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
    }

    /// <summary>
    /// 只刷新"运行中"标记：查主机的 currentgame，改已有 AppEntry 的 IsRunning。
    /// 不重建列表，所以不会有闪烁。
    /// </summary>
    private async Task RefreshRunningFlagsAsync(string host)
    {
        if (AppList.ItemsSource is not IEnumerable<AppEntry> apps)
        {
            return;
        }

        var list = apps.ToList();
        if (list.Count == 0)
        {
            return;
        }

        _lastRunningCheckTick = Environment.TickCount64;
        var generation = _hostPageGeneration;
        var pageEntry = _currentHostEntry;
        var httpsPort = _currentHostPort;

        var current = await Task.Run(() => HostApi.GetCurrentGame(host, httpsPort));

        // 等的时候可能已经换主机/离开页面（同地址不同端口也是另一台）
        if (generation != _hostPageGeneration ||
            !ReferenceEquals(pageEntry, _currentHostEntry) ||
            httpsPort != _currentHostPort ||
            !string.Equals(_currentHost, host, StringComparison.OrdinalIgnoreCase) ||
            HostPage.Visibility != Visibility.Visible)
        {
            return;
        }

        foreach (var app in list)
        {
            app.SetRunning(current != 0 && app.Id == current);
        }

        HostStatus.Text = current == 0
            ? $"{list.Count} 个应用"
            : $"{list.Count} 个应用 · 运行中：{list.FirstOrDefault(a => a.IsRunning)?.Title ?? current.ToString()}";
    }
    private async Task LoadAppsAsync(string host, int httpsPort = 47984)
    {
        // 记录旧内容：读取失败或中途离开时要恢复，否则页面会变成空白列表
        var previous = AppList.ItemsSource;
        var generation = _hostPageGeneration;
        var pageEntry = _currentHostEntry;
        var pagePort = _currentHostPort;

        HostLoading.IsActive = true;
        HostMessage.Text = "正在读取应用列表…";
        HostStatus.Text = string.Empty;

        var result = await Task.Run(() => HostApi.GetAppList(host, httpsPort));

        LogDiag($"LoadApps: host={host} port={httpsPort} success={result.Success} apps={result.Apps.Count} hostVisible={HostPage.Visibility}");

        // 等的时候用户可能已经返回或换了主机（含同地址不同端口）：旧结果不能落到新页面
        var samePage = generation == _hostPageGeneration &&
                       ReferenceEquals(pageEntry, _currentHostEntry) &&
                       pagePort == _currentHostPort;
        if (!samePage ||
            !string.Equals(_currentHost, host, StringComparison.OrdinalIgnoreCase) ||
            HostPage.Visibility != Visibility.Visible)
        {
            // 同一代页面才恢复旧内容；换页/换电脑时不碰新页面的列表和加载圈
            if (generation == _hostPageGeneration)
            {
                HostLoading.IsActive = false;
                if (previous is not null && AppList.ItemsSource is null)
                {
                    AppList.ItemsSource = previous;
                }
            }
            return;
        }

        HostLoading.IsActive = false;
        HostMessage.Text = result.Success ? string.Empty : result.Message;
        HostStatus.Text = result.Success ? result.Message : "读取失败";
        AppList.ItemsSource = result.Success ? result.Apps : previous;
        _cardRowsRetries = 0;
        ApplyAppCardRows();
        QueueAppCardSizeUpdate();
        AppScroll.ChangeView(0, null, null, disableAnimation: true);
        QueueAppEdgeFade();   // 等新列表完成布局后，重新判断两端是否还能滚

        if (result.Success)
        {
            _ = LoadBoxArtAsync(host, result.Apps, httpsPort);
        }
    }

    /// <summary>逐张拉主机的封面图（3 路上限）；离开页面或换主机就停。</summary>
    private async Task LoadBoxArtAsync(string host, IReadOnlyList<AppEntry> apps, int httpsPort = 47984)
    {
        var generation = _hostPageGeneration;
        var pageEntry = _currentHostEntry;
        using var gate = new SemaphoreSlim(3);

        var tasks = apps.Select(async app =>
        {
            await gate.WaitAsync();
            try
            {
                if (!IsCurrent(host))
                {
                    return;
                }

                var bytes = await Task.Run(() => HostApi.GetBoxArt(host, app.Id, httpsPort));
                if (bytes is null || !IsCurrent(host))
                {
                    return;   // 主机没给这张图，保持占位图
                }

                var bitmap = await DecodeImageAsync(bytes);
                if (bitmap is not null && IsCurrent(host))
                {
                    app.BoxArt = bitmap;
                }
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);

        bool IsCurrent(string h) =>
            generation == _hostPageGeneration &&
            ReferenceEquals(pageEntry, _currentHostEntry) &&
            _currentHostPort == httpsPort &&
            string.Equals(_currentHost, h, StringComparison.OrdinalIgnoreCase) &&
            HostPage.Visibility == Visibility.Visible;
    }

    private static async Task<BitmapImage?> DecodeImageAsync(byte[] bytes)
    {
        try
        {
            var stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream);
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
            writer.Dispose();

            stream.Seek(0);

            // 卡片只有 170 DIP 宽，按 340 px 解码就够，省内存
            var bitmap = new BitmapImage { DecodePixelWidth = 340 };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>当前应用页上下文是否仍是发起异步调用时的那一台（条目引用 + HTTPS 端口 + 代次）。</summary>
    private bool IsHostPageContextCurrent(HostEntry? pageEntry, int httpsPort, int generation) =>
        generation == _hostPageGeneration &&
        ReferenceEquals(pageEntry, _currentHostEntry) &&
        httpsPort == _currentHostPort;

    /// <summary>离开电脑应用页：作废在途请求并清空预设选择器。只清页面上下文，不动全局默认设置。</summary>
    private void ClearHostPageContext()
    {
        _currentHost = null;
        _currentHostEntry = null;
        _hostPageGeneration++;
        RefreshHostPresetPicker(null);
    }

    /// <summary>
    /// HostStore.Save 失败后整表重载会换掉全部 HostEntry 实例；若应用页还开着，
    /// 把当前条目重新绑定到新列表中的同一条记录，避免预设选择器写到已脱离 _hosts 的旧对象上。
    /// </summary>
    private void RebindHostPageAfterHostsReload()
    {
        if (_currentHostEntry is not { } old || _hosts.Contains(old))
        {
            return;
        }

        var replacement = _hosts.FirstOrDefault(h =>
            h.Port == old.Port &&
            string.Equals(h.Address, old.Address, StringComparison.OrdinalIgnoreCase));
        if (replacement is null)
        {
            ClearHostPageContext();
            return;
        }

        _currentHostEntry = replacement;
        _currentHostPort = replacement.HttpsPort;
        RefreshHostPresetPicker(replacement);
    }

    private void HostBackButton_Click(object sender, RoutedEventArgs e)
    {
        ClearHostPageContext();
        SettingsHost.Visibility = Visibility.Collapsed;
        SwitchPage(HostPage, ComputersPage);
    }

    private async void HostRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentHost is { } host)
        {
            await LoadAppsAsync(host, _currentHostPort);
        }
    }

    private async void AppCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) { return; }
        if (element.DataContext is not AppEntry app) { return; }
        if (_currentHost is not { } host) { return; }
        var pageEntry = _currentHostEntry;
        var httpsPort = _currentHostPort;
        var generation = _hostPageGeneration;

        // 正在运行的卡片：先问要做什么（恢复串流 / 结束主机上的应用）
        if (app.IsRunning)
        {
            ShowRunningAppMenu(element, host, app, e.GetPosition(element), httpsPort);
            return;
        }

        // 主机上已有别的应用在跑：问是恢复它，还是结束它并启动这张卡片
        try
        {
            var current = await Task.Run(() => HostApi.GetCurrentGame(host, httpsPort));
            // 等的时候已经返回/换了一台电脑（含同地址不同端口）：旧回包不能弹到新页面或开错主机
            if (!IsHostPageContextCurrent(pageEntry, httpsPort, generation))
            {
                LogDiag($"AppCard_Tapped: 丢弃过期查询 host={host} port={httpsPort} gen={generation} currentGen={_hostPageGeneration}");
                return;
            }
            if (current > 0 && current != app.Id)
            {
                var running = (AppList.ItemsSource as IEnumerable<AppEntry>)?.FirstOrDefault(a => a.Id == current);
                ShowSwitchAppMenu(element, host, running, app, e.GetPosition(element), pageEntry, generation);
                return;
            }
        }
        catch
        {
            // 查询失败就按普通启动走（前提是仍停在原来那台电脑的应用页）
            if (!IsHostPageContextCurrent(pageEntry, httpsPort, generation))
            {
                return;
            }
        }

        OpenStreamWindow(host, demo: false, app.Id, app.Title, httpPortHint: httpsPort + 5);
    }

    /// <summary>主机已有应用在跑时点别的卡片：恢复运行中的应用 / 结束它并启动新应用。</summary>
    private void ShowSwitchAppMenu(FrameworkElement target, string host, AppEntry? running, AppEntry targetApp,
                                   Windows.Foundation.Point position, HostEntry? pageEntry, int generation)
    {
        var flyout = new MenuFlyout();
        var httpsPort = _currentHostPort;

        var runningTitle = running?.Title ?? "正在运行的应用";
        var runningId = running?.Id ?? 0;

        var resume = new MenuFlyoutItem
        {
            Text = $"恢复运行中的应用（{runningTitle}）",
            Icon = new FontIcon { Glyph = "\uE768" },
        };
        resume.Click += (_, _) => OpenStreamWindow(host, demo: false,
            runningId > 0 ? runningId : targetApp.Id, runningTitle, httpPortHint: httpsPort + 5);

        var switchTo = new MenuFlyoutItem
        {
            Text = $"退出当前应用并启动「{targetApp.Title}」",
            Icon = new FontIcon { Glyph = "\uE71A" },
        };
        switchTo.Click += async (_, _) =>
        {
            // 菜单是这台电脑的：操作前确认没换页；结束请求也固定用这台电脑的端口
            if (!IsHostPageContextCurrent(pageEntry, httpsPort, generation))
            {
                return;
            }

            HostStatus.Text = $"正在结束「{runningTitle}」…";
            try
            {
                await Task.Run(() => HostApi.CancelRunningApp(host, httpsPort));
            }
            catch { }

            await Task.Delay(600);   // 给主机一点时间回收会话
            if (!IsHostPageContextCurrent(pageEntry, httpsPort, generation))
            {
                return;
            }

            OpenStreamWindow(host, demo: false, targetApp.Id, targetApp.Title, httpPortHint: httpsPort + 5);
        };

        flyout.Items.Add(resume);
        flyout.Items.Add(switchTo);

        LocalizedUi.Menu(flyout);
        flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    /// <summary>运行中卡片的菜单：恢复串流 / 让主机退出当前应用。</summary>
    private void ShowRunningAppMenu(FrameworkElement target, string host, AppEntry app, Windows.Foundation.Point position, int httpsPort)
    {
        var flyout = new MenuFlyout();

        var resume = new MenuFlyoutItem
        {
            Text = "恢复串流",
            Icon = new FontIcon { Glyph = "\uE768" },   // ▶
        };
        resume.Click += (_, _) => OpenStreamWindow(host, demo: false, app.Id, app.Title, httpPortHint: httpsPort + 5);

        var stop = new MenuFlyoutItem
        {
            Text = "退出当前应用并结束串流",
            Icon = new FontIcon { Glyph = "\uE71A" },   // 取消
        };
        stop.Click += async (_, _) => await EndRunningAppAsync(host, app, httpsPort);

        flyout.Items.Add(resume);
        flyout.Items.Add(stop);

        LocalizedUi.Menu(flyout);
        flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    /// <summary>让主机结束当前应用（Sunshine /cancel），然后把"运行中"标记刷新掉。</summary>
    private async Task EndRunningAppAsync(string host, AppEntry app, int httpsPort)
    {
        var pageEntry = _currentHostEntry;
        var generation = _hostPageGeneration;
        if (!IsHostPageContextCurrent(pageEntry, httpsPort, generation))
        {
            return;
        }

        HostStatus.Text = $"正在让主机退出「{app.Title}」…";

        bool ok;
        try
        {
            ok = await Task.Run(() => HostApi.CancelRunningApp(host, httpsPort));
        }
        catch
        {
            ok = false;
        }

        if (!IsHostPageContextCurrent(pageEntry, httpsPort, generation) ||
            !string.Equals(_currentHost, host, StringComparison.OrdinalIgnoreCase)) { return; }

        HostStatus.Text = ok ? $"已请求主机退出「{app.Title}」" : $"让主机退出「{app.Title}」失败";
        await RefreshRunningFlagsAsync(host);
    }

    /// <summary>单行卡片：一格滚轮横移一张卡（170 + 32 间距），带平滑动画。</summary>
    private void AppScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(AppScroll).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        var cardStep = (AppList.Items.OfType<AppEntry>().FirstOrDefault()?.SlotWidth ?? 170 * 1.05) + 8;
        var notches = Math.Max(1, Math.Abs(delta) / 120);
        var direction = delta > 0 ? -1 : 1;
        var target = Math.Clamp(
            AppScroll.HorizontalOffset + direction * notches * cardStep,
            0,
            AppScroll.ScrollableWidth);

        AppScroll.ChangeView(target, null, null, disableAnimation: false);
        e.Handled = true;
    }

    // ---------------- 串流窗口（画面独立） ----------------

    private void OpenStreamWindow(string host, bool demo, int appId = 1, string? appTitle = null, int httpPortHint = 0)
    {
        try
        {
            // 手柄震动测试占用本地 SDL 手柄层：测试进行中不创建串流窗口，避免与串流输入互相干扰
            if (_rumbleTestRunning)
            {
                LogDiag("OpenStreamWindow: 手柄震动测试进行中，暂不开始串流");
                try
                {
                    HostStatus.Text = "手柄震动测试进行中，请稍候再开始串流。";
                    TestDualSenseRumbleText.Text = "手柄震动测试进行中，请稍候再开始串流。";
                }
                catch { }
                return;
            }

            LogDiag($"OpenStreamWindow: host={host} demo={demo} appId={appId} title={appTitle} existing={_streamWindow?.Host ?? "null"}");

            if (httpPortHint <= 0 && !demo)
            {
                // 在"发起这次串流"的时刻记下目标主机的 HTTP 端口（之后切页、换流重开都不能改掉它）：
                // 当前页正在看的就是这个目标 host 时，用它的 HTTP 端口帮助区分同地址多台主机（FRP 端口映射）。
                httpPortHint = CurrentTargetHttpPortHint(host);
                if (httpPortHint == 0)
                {
                    httpPortHint = FindHostForTarget(host)?.Port ?? 47989;
                }
            }

            if (_streamWindow is { } existing)
            {
                if (existing.IsClosing)
                {
                    _pendingOpen = (host, demo, appId, appTitle, httpPortHint);
                    return;
                }

                // 已经在放同一个流：直接把窗口提到前面
                if (existing.IsDemo == demo &&
                    string.Equals(existing.Host, host, StringComparison.OrdinalIgnoreCase) &&
                    (demo || (existing.AppId == appId && existing.HostPort == httpPortHint)))
                {
                    existing.Activate();
                    return;
                }

                // 换流：先关旧窗口（它会 MS_Stop + ML_Close），关完再开新的（连同这次目标的端口提示一起记住）
                _pendingOpen = (host, demo, appId, appTitle, httpPortHint);
                existing.Close();
                return;
            }

            // 按这次实际要连的目标 host + HTTP 端口取端口/证书指纹（不是当前页面残留的 _currentHost/_currentHostPort）
            var launchSettings = MakeStreamSettings(host, httpPortHint, out bool usesPreset);
            var window = new StreamWindow(host, demo, launchSettings, appId, appTitle, usesPreset);
            window.Closed += OnStreamWindowClosed;
            _streamWindow = window;
            window.Activate();
            LogDiag($"OpenStreamWindow: 新串流窗口已激活 host={host} appId={appId}");
        }
        catch (Exception ex)
        {
            LogDiag($"OpenStreamWindow failed: {ex}");
            _streamWindow = null;
            try
            {
                HostStatus.Text = "打开串流窗口失败：" + ex.Message;
            }
            catch { }
        }
    }

    /// <summary>
    /// 发起串流时，若当前页正在查看的恰好就是目标 host，返回它的 HTTP 端口作为消歧提示；
    /// 否则返回 0（由 MakeStreamSettings 按目标 host 自己在电脑列表里找）。
    /// </summary>
    private int CurrentTargetHttpPortHint(string host)
    {
        if (!string.IsNullOrEmpty(_currentHost) &&
            string.Equals(_currentHost, host, StringComparison.OrdinalIgnoreCase) &&
            _currentHostPort > 5)
        {
            return _currentHostPort + 5;   // _currentHostPort 是 HTTPS（HTTP - 5）
        }

        return 0;
    }

    /// <summary>
    /// 复制一份设置并带上**这次实际串流目标**的 HTTP 端口和主机证书指纹
    /// （非 47989 的主机要按它的端口算 HTTPS/RTSP；native 串流也要用对这台主机的 pin）。
    /// </summary>
    private StreamSettings MakeStreamSettings(string host, int httpPortHint, out bool usesPreset)
    {
        // 不能用当前页面残留的 _currentHost/_currentHostPort：ML_AUTOSTART 自动启动串流时
        // 根本没进过主机页（_currentHost 为 null、_currentHostPort 是默认值），旧代码按空地址查 pin
        // 永远查不到 → 串流被 native 的 pin 校验直接挡掉（还会误提示"删除后重新配对"）。
        // 这里按实际目标 host 在电脑列表里找条目，用条目的 HTTP 端口 + 实际目标 host 查 pin。
        var entry = FindHostForTarget(host, httpPortHint);
        var preset = _presetStore.Find(entry?.StreamPresetId);
        usesPreset = preset != null;
        var copy = preset?.ApplyTo(_settings) ?? _settings.Clone();
        if (entry is not null)
        {
            copy.HostPort = entry.Port;
            // hosts.json 的指纹按 HTTP 端口存：必须用 HTTP 端口查，而不是 HTTPS 端口
            copy.HostCertSha256 = HostStore.GetServerCertFingerprint(_hosts, host, entry.Port);
            if (copy.HostCertSha256.Length == 0)
            {
                // 按主机名命中的条目（如 ML_AUTOSTART=<hostname>）：pin 记录在条目自身上
                copy.HostCertSha256 = entry.ServerCertSha256;
            }

            LogDiag($"MakeStreamSettings: target={host} entry={entry.Address}:{entry.Port} httpPort={copy.HostPort} " +
                    $"pin={(copy.HostCertSha256.Length == 0 ? "none" : copy.HostCertSha256[..Math.Min(12, copy.HostCertSha256.Length)] + "…")}");
            return copy;
        }

        // 没登记的地址（未保存的临时目标 / demo）：沿用发起时的端口提示或当前页面的端口，
        // 仍按实际目标 host + HTTP 端口查 pin（可能为空）。
        var fallbackHttpPort = httpPortHint > 0
            ? httpPortHint
            : (_currentHostPort > 5 ? _currentHostPort + 5 : 47989);
        copy.HostPort = fallbackHttpPort;
        copy.HostCertSha256 = HostStore.GetServerCertFingerprint(_hosts, host, fallbackHttpPort);
        LogDiag($"MakeStreamSettings: target={host} 未登记，回退 httpPort={copy.HostPort} " +
                $"pin={(copy.HostCertSha256.Length == 0 ? "none" : "set")}");
        return copy;
    }

    /// <summary>
    /// 找实际串流目标对应的已记录主机：按 Address / AltAddresses 精确匹配（同 IP 不同端口是不同机器）。
    /// 同一地址配了多台（FRP 端口映射）时只认端口提示命中的那台；地址没命中再按主机名（Name）唯一匹配。
    /// </summary>
    private HostEntry? FindHostForTarget(string host, int httpPortHint = 0)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        var trimmed = host.Trim();
        bool AddressMatches(HostEntry h) =>
            string.Equals(h.Address, trimmed, StringComparison.OrdinalIgnoreCase) ||
            (h.AltAddresses is not null &&
             h.AltAddresses.Any(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase)));

        var byAddress = _hosts.Where(AddressMatches).ToList();
        if (byAddress.Count > 0)
        {
            if (httpPortHint > 0)
            {
                return byAddress.FirstOrDefault(h => h.Port == httpPortHint);
            }

            return byAddress.Count == 1 ? byAddress[0] : null;
        }

        // 地址没命中：ML_AUTOSTART 之类可能给的是主机名（与记录里的 Name 一致）
        var byName = _hosts.Where(h =>
            !string.IsNullOrWhiteSpace(h.Name) &&
            string.Equals(h.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 0)
        {
            return null;
        }

        if (httpPortHint > 0)
        {
            byName.RemoveAll(h => h.Port != httpPortHint);
        }

        return byName.Count == 1 ? byName[0] : null;
    }

    private async void OnStreamWindowClosed(object? sender, WindowEventArgs args)
    {
        if (sender is not StreamWindow window)
        {
            return;
        }

        window.Closed -= OnStreamWindowClosed;
        var quitAfter = window.QuitAfterStream;

        // Keep the closing window registered until its native session and HWNDs are gone.
        await window.NativeCleanup;
        if (!ReferenceEquals(_streamWindow, window))
        {
            return;
        }
        _streamWindow = null;
        if (_pendingOpen is { } pending)
        {
            _pendingOpen = null;
            OpenStreamWindow(pending.Host, pending.Demo, pending.AppId, pending.AppTitle, pending.HttpPortHint);
            return;
        }

        LogDiag($"OnStreamWindowClosed: quitAfter={quitAfter} pending={_pendingOpen is not null} " +
                $"computers.vis={ComputersPage.Visibility} settings.vis={SettingsHost.Visibility} " +
                $"about.vis={AboutHost.Visibility} active={_activePage?.Name ?? "null"}");

        // 只有不是「换流重开」的时候才按设置退出
        if (quitAfter && _pendingOpen is null)
        {
            Application.Current.Exit();
            return;
        }

        // 回到主窗口：确保可见并激活，避免出现「空白窗口」
        try
        {
            AppWindow.Show();
            Activate();
            LogDiag("main window shown+activated after stream close");
            var resumedAt = Environment.TickCount64;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => LogDiag($"post-stream UI dispatch: {Environment.TickCount64 - resumedAt} ms"));
        }
        catch (Exception ex)
        {
            LogDiag($"main window show failed: {ex.Message}");
        }

        // 关闭串流后不主动切回主页：保留关闭前所在的页面（通常是主机详情页）。
        // 只有当前页不可见时才回退到电脑页兜底。
        if (_activePage is not { } current || current.Visibility != Visibility.Visible)
        {
            ClearHostPageContext();
            HostPage.Visibility = Visibility.Collapsed;
            SwitchPage(_activePage, ComputersPage);
        }
        LogDiag($"page kept: active={_activePage?.Name ?? "null"} " +
                $"computers.vis={ComputersPage.Visibility} host.vis={HostPage.Visibility} " +
                $"settings.vis={SettingsHost.Visibility} about.vis={AboutHost.Visibility}");
        NormalizeActivePageOpacity();
    }

    // ---------------- 设置页 ----------------

    private async void CustomFpsButton_Click(object sender, RoutedEventArgs e)
    {
        var box = new NumberBox
        {
            Header = "刷新率（Hz）",
            Minimum = 10,
            Maximum = 500,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = _settings.Fps > 0 ? _settings.Fps : 60,
        };

        var dialog = new ContentDialog
        {
            Title = "添加自定义刷新率",
            Content = box,
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        if (await dialog.ShowLocalizedAsync() != ContentDialogResult.Primary || double.IsNaN(box.Value))
        {
            return;
        }

        var fps = (int)Math.Round(box.Value);
        if (fps < 10 || fps > 500)
        {
            PersistSettings("刷新率超出范围（10–500 Hz）");
            return;
        }

        if (!_settings.CustomRefreshRates.Contains(fps))
        {
            _settings.CustomRefreshRates.Add(fps);
            FpsBox.Items.Add(new ComboBoxItem { Content = $"{fps} Hz", Tag = fps });
        }

        _settings.Fps = fps;
        FpsBox.SelectedIndex = FpsBox.Items.Count - 1;
        PersistSettings($"已添加刷新率：{fps} Hz");
    }

    private async void AboutGithubLink_Click(object sender, RoutedEventArgs e)
    {
        // HyperlinkButton 自己不会导航，必须显式打开；用 Launcher 在 WinUI 里最可靠
        var uri = new Uri("https://github.com/Apkeniqo/Moonlight-WinUI");
        bool opened = false;
        try
        {
            opened = await Windows.System.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[about] LaunchUriAsync failed: {ex}");
        }

        if (!opened)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = uri.ToString(),
                    UseShellExecute = true,
                });
                opened = true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[about] Process.Start failed: {ex}");
            }
        }

        if (!opened)
        {
            PersistSettings("无法打开浏览器，请手动访问 github.com/Apkeniqo/Moonlight-WinUI");
        }
    }

    // ---------------- 检查更新 ----------------

#if MICROSOFT_STORE
    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-windows-store://pdp/?productid=9N8NH16J46GB")))
            {
                AboutUpdateStatus.Text = string.Empty;
                return;
            }
        }
        catch (Exception ex) { LogDiag($"Store launch failed: {ex.HResult:X8}"); }
        AboutUpdateStatus.Text = Locale.T("请打开 Microsoft Store，在库中检查更新。");
    }
#else
    private bool _updateChecking;

    private sealed record ReleaseAsset(string Name, string Url, string? Digest);
    private sealed record ReleaseInfo(string Tag, string HtmlUrl, string Body, List<ReleaseAsset> Assets);

    // 动态值只在取得目标语言模板后填入，不参与词表匹配或模板捕获。
    private static string LocalizeUpdateFormat(string template, params object[] args)
    {
        return string.Format(Locale.T(template), args);
    }

    // 发布说明是外部正文：逐段查词表，保留原有段落分隔；段内 URL 原样保留，只翻译其余片段。
    private static readonly Regex UpdateParagraphSeparator = new(@"(\r?\n(?:[ \t]*\r?\n)+)", RegexOptions.Compiled);
    private static readonly Regex UpdateUrlPattern = new(@"(https?://[^\s<>""]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string LocalizeUpdateBody(string body)
    {
        var paragraphs = UpdateParagraphSeparator.Split(body);
        for (var i = 0; i < paragraphs.Length; i++)
        {
            if (i % 2 == 1) continue;
            var translated = new System.Text.StringBuilder();
            foreach (var fragment in UpdateUrlPattern.Split(paragraphs[i]))
                translated.Append(UpdateUrlPattern.IsMatch(fragment) ? fragment : Locale.T(fragment));
            paragraphs[i] = translated.ToString();
        }
        return string.Join(string.Empty, paragraphs);
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateChecking)
        {
            return;
        }

        _updateChecking = true;
        CheckUpdateButton.IsEnabled = false;
        UpdateCheckRing.Visibility = Visibility.Visible;
        UpdateCheckRing.IsActive = true;
        AboutUpdateStatus.Text = Locale.T("正在检查更新…");

        try
        {
            var rel = await FetchLatestReleaseAsync();
            if (rel is null)
            {
                AboutUpdateStatus.Text = string.Empty;
                await ShowInfoDialogAsync(Locale.T("检查更新失败"), Locale.T("无法访问 GitHub，请检查网络（或代理）后重试。"));
                return;
            }

            var remote = ParseVersion(rel.Tag);
            var local = ParseVersion(AppVersion.Current);
            var isNewer = remote is not null && local is not null && remote > local;
            LogDiag($"update check: local={AppVersion.Current} remote={rel.Tag} result={(isNewer ? "new" : "up-to-date")}");

            if (!isNewer)
            {
                AboutUpdateStatus.Text = string.Empty;
                await ShowInfoDialogAsync(Locale.T("已是最新版本"), LocalizeUpdateFormat("当前版本 v{0}，没有可用更新。", AppVersion.Current));
                return;
            }

            AboutUpdateStatus.Text = LocalizeUpdateFormat("发现新版本 {0}", rel.Tag);
            switch (await ShowUpdatePromptAsync(rel))
            {
                case "download":
                    await DownloadInstallerAsync(rel);
                    break;

                case "github":
                    await Windows.System.Launcher.LaunchUriAsync(new Uri(rel.HtmlUrl));
                    AboutUpdateStatus.Text = string.Empty;
                    break;

                default:
                    AboutUpdateStatus.Text = string.Empty;
                    break;
            }
        }
        catch (Exception ex)
        {
            LogDiag($"update: failed {ex.Message}");
            AboutUpdateStatus.Text = string.Empty;
            await ShowInfoDialogAsync(Locale.T("检查更新失败"), ex.Message);
        }
        finally
        {
            UpdateCheckRing.IsActive = false;
            UpdateCheckRing.Visibility = Visibility.Collapsed;
            CheckUpdateButton.IsEnabled = true;
            _updateChecking = false;
        }
    }

    /// <summary>取 GitHub 最新 release（公开仓库，无需 token）。失败返回 null。</summary>
    private static async Task<ReleaseInfo?> FetchLatestReleaseAsync()
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MoonlightForPC/" + AppVersion.Current);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            var json = await http.GetStringAsync("https://api.github.com/repos/Apkeniqo/Moonlight-WinUI/releases/latest");
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
            var htmlUrl = root.TryGetProperty("html_url", out var u) ? (u.GetString() ?? string.Empty) : string.Empty;
            var body = root.TryGetProperty("body", out var b) ? (b.GetString() ?? string.Empty) : string.Empty;

            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;
                    var url = a.TryGetProperty("browser_download_url", out var d) ? (d.GetString() ?? string.Empty) : string.Empty;
                    var digest = a.TryGetProperty("digest", out var g) && g.ValueKind == System.Text.Json.JsonValueKind.String
                        ? g.GetString() : null;
                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url))
                    {
                        assets.Add(new ReleaseAsset(name, url, digest));
                    }
                }
            }

            return string.IsNullOrEmpty(tag) ? null : new ReleaseInfo(tag, htmlUrl, body, assets);
        }
        catch (Exception ex)
        {
            LogDiag($"update: fetch failed {ex.Message}");
            return null;
        }
    }

    private static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = text.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut > 0)
        {
            s = s[..cut];
        }

        return Version.TryParse(s, out var v) ? v : null;
    }

    private async Task<string> ShowUpdatePromptAsync(ReleaseInfo rel)
    {
        var body = string.IsNullOrWhiteSpace(rel.Body) ? Locale.T("（该版本未提供更新说明）") : LocalizeUpdateBody(TrimReleaseBody(rel.Body));
        var dialog = new ContentDialog
        {
            Title = LocalizeUpdateFormat("发现新版本 {0}", rel.Tag),
            Content = new ScrollViewer
            {
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = body,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Tag = "Literal", // 正文已逐段本地化；禁止绑定器把含 URL 的整段再次送入词表。
                },
            },
            PrimaryButtonText = Locale.T("下载并安装"),
            SecondaryButtonText = Locale.T("打开 GitHub"),
            CloseButtonText = Locale.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        return (await dialog.ShowLocalizedAsync()) switch
        {
            ContentDialogResult.Primary => "download",
            ContentDialogResult.Secondary => "github",
            _ => "cancel",
        };
    }

    private static string TrimReleaseBody(string body)
    {
        var text = body.Replace("\r\n", "\n").Trim();
        if (text.Length <= 1500) return text;
        var cut = 1500;
        // 截断点不能把 UTF-16 代理对拆成孤立的高代理项（说明里的 emoji 等会变乱码）。
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "\n\n" + Locale.T("…（完整说明见 GitHub）");
    }

#endif
    private async Task ShowInfoDialogAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "确定",
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowLocalizedAsync();
    }

    /// <summary>下载安装包到临时目录，完成后可立即运行。</summary>
#if !MICROSOFT_STORE
    private enum InstallerDownloadStatus { Verified, Incomplete, DigestMismatch }
    private sealed record InstallerDownloadResult(InstallerDownloadStatus Status, long ReceivedBytes, long ExpectedBytes);

    /// <summary>只接受与 release 标签同一版本的正式安装包名（MoonlightForPC-Setup-&lt;version&gt;.exe）。</summary>
    private static bool TryGetReleaseInstallerName(string? tag, out string installerName)
    {
        installerName = string.Empty;
        if (string.IsNullOrWhiteSpace(tag)) return false;
        var version = tag.Trim();
        if (version[0] == 'v' || version[0] == 'V') version = version[1..];
        // 只认纯数字点分的版本号：预发布后缀等不能落到另一个正式包名；包名沿用标签里的原始写法（含日期版本的零填充）。
        if (version.Length == 0 || !Version.TryParse(version, out _) || version.Any(c => c != '.' && (c < '0' || c > '9'))) return false;
        installerName = $"MoonlightForPC-Setup-{version}.exe";
        return true;
    }

    /// <summary>资产名必须与当前 release 的版本精确一致，且只能有一个候选；任意 .exe 都不算。</summary>
    private static bool TrySelectInstallerAsset(ReleaseInfo rel, out string expectedName, out ReleaseAsset? asset)
    {
        asset = null;
        if (!TryGetReleaseInstallerName(rel.Tag, out expectedName)) return false;
        ReleaseAsset? found = null;
        foreach (var candidate in rel.Assets)
        {
            if (!string.Equals(candidate.Name, expectedName, StringComparison.Ordinal)) continue;
            if (found is not null) return false; // 同名歧义：不猜测哪一个才是真的
            found = candidate;
        }
        asset = found;
        return found is not null;
    }

    /// <summary>GitHub release asset 的 digest 只接受 sha256:&lt;64 位十六进制&gt;；缺失、空值或其他算法一律不通过。</summary>
    private static bool TryParseSha256Digest(string? digest, out byte[] hash)
    {
        hash = Array.Empty<byte>();
        const string prefix = "sha256:";
        if (digest is null || digest.Length != prefix.Length + 64 ||
            !digest.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var hex = digest.AsSpan(prefix.Length);
        foreach (var c in hex)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        hash = Convert.FromHexString(hex);
        return true;
    }

    /// <summary>下载安装包并校验落盘内容的 SHA-256；只返回结果，绝不启动任何进程。</summary>
    private static async Task<InstallerDownloadResult> DownloadAndVerifyInstallerAsync(
        System.Net.Http.HttpClient http, string url, string file, byte[] expectedSha256, Action<long, long> reportProgress)
    {
        using var resp = await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;

        long read = 0;
        await using (var src = await resp.Content.ReadAsStreamAsync())
        await using (var dst = System.IO.File.Create(file))
        {
            var buf = new byte[81920];
            int n;
            while ((n = await src.ReadAsync(buf)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n));
                read += n;
                reportProgress(read, total);
            }
        }

        // 原有 Content-Length 完整性检查保留：网络/代理中断时流会提前 EOF，先快速拒绝半截文件。
        if (total > 0 && read != total)
        {
            return new InstallerDownloadResult(InstallerDownloadStatus.Incomplete, read, total);
        }

        // 长度一致也不能证明内容正确（可能被替换或截断后重写长度）；运行前必须核对 GitHub 返回的 SHA-256。
        await using var check = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read,
            System.IO.FileShare.Read, 81920, System.IO.FileOptions.Asynchronous);
        var actualSha256 = await SHA256.HashDataAsync(check);
        var verified = CryptographicOperations.FixedTimeEquals(actualSha256, expectedSha256);
        return new InstallerDownloadResult(verified ? InstallerDownloadStatus.Verified : InstallerDownloadStatus.DigestMismatch, read, total);
    }

    /// <summary>手动下载入口沿用 GitHub release 的 html_url；返回异常时退回仓库的发布页。</summary>
    private static Uri ReleasePageUri(ReleaseInfo rel)
    {
        if (Uri.TryCreate(rel.HtmlUrl, UriKind.Absolute, out var page) &&
            page.Scheme == Uri.UriSchemeHttps &&
            string.Equals(page.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return page;
        }
        return new Uri("https://github.com/Apkeniqo/Moonlight-WinUI/releases/latest");
    }

    private static async Task OpenReleasePageAsync(Uri uri)
    {
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(uri)) return;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[update] LaunchUriAsync failed: {ex.HResult:X8}"); }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
            return;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[update] Process.Start failed: {ex.HResult:X8}"); }
        LogDiag($"update: cannot open release page {uri.AbsoluteUri}");
    }

    /// <summary>拒绝自动安装时只提供既有手动发布页入口；沿用 ShowLocalizedAsync 的原有翻译机制。</summary>
    private async Task ShowUpdateManualAsync(ReleaseInfo rel, string title, string message)
    {
        var page = ReleasePageUri(rel);
        var dialog = new ContentDialog
        {
            Title = Locale.T(title),
            // 提示正文由调用方先本地化；发布页链接仅作为模板参数填入，整段不再交给词表。
            Content = new TextBlock { Text = message + "\n\n" + LocalizeUpdateFormat("发布页：{0}", page.AbsoluteUri), TextWrapping = TextWrapping.Wrap, Tag = "Literal" },
            SecondaryButtonText = Locale.T("打开 GitHub"),
            CloseButtonText = Locale.T("取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        if (await dialog.ShowLocalizedAsync() == ContentDialogResult.Secondary)
            await OpenReleasePageAsync(page);
    }

    /// <summary>只清理本次唯一创建的安装文件和空目录，不递归、不触碰其他内容。</summary>
    private static void DeleteUpdateDownload(string dir, string file)
    {
        try { if (System.IO.File.Exists(file)) System.IO.File.Delete(file); } catch { }
        try
        {
            if (System.IO.Directory.Exists(dir) && !System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                System.IO.Directory.Delete(dir);
        }
        catch { }
    }

    /// <summary>下载并校验与当前 release 版本精确匹配的安装包；只有 SHA-256 摘要通过后才运行。</summary>
    private async Task DownloadInstallerAsync(ReleaseInfo rel)
    {
        if (!TrySelectInstallerAsset(rel, out var expectedName, out var asset) || asset is null)
        {
            AboutUpdateStatus.Text = string.Empty;
            LogDiag($"update: installer asset rejected tag={rel.Tag} expected={expectedName}");
            await ShowUpdateManualAsync(rel, "未找到匹配的安装包",
                string.IsNullOrEmpty(expectedName)
                    ? Locale.T("该版本的标签无法与正式安装包文件名精确匹配，已停止应用内安装。请到 GitHub 发布页手动下载。")
                    : LocalizeUpdateFormat("该版本没有唯一对应 {0} 的安装包，已停止应用内安装。请到 GitHub 发布页手动下载。", expectedName));
            return;
        }

        if (!TryParseSha256Digest(asset.Digest, out var expectedSha256))
        {
            AboutUpdateStatus.Text = string.Empty;
            LogDiag($"update: sha256 digest missing or malformed for {asset.Name}; install refused");
            await ShowUpdateManualAsync(rel, "缺少安装包校验值",
                Locale.T("GitHub 未返回该安装包的有效 SHA-256 校验值，已拒绝运行。请到 GitHub 发布页手动下载并核对 SHA-256。"));
            return;
        }

        // 每次用独立唯一子目录：旧目录可能属于别的账户/被占用，同一秒内的重试也不能复用。
        // 优先放应用自己的数据目录（系统临时目录在部分环境会被拦截），失败再退回 Temp。
        var candidates = new System.Collections.Generic.List<string>
        {
            // exe 同目录（便携/开发版可写；这可能是应用唯一确定能写的目录）
            System.IO.Path.Combine(AppContext.BaseDirectory, "update"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoonlightForPC", "update"),
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MoonlightForPC-update"),
        };

        string? dir = null;
        foreach (var baseDir in candidates)
        {
            try
            {
                var attempt = System.IO.Path.Combine(baseDir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
                dir = System.IO.Directory.CreateDirectory(attempt).FullName;
                break;
            }
            catch (Exception ex)
            {
                LogDiag($"update: prepare dir failed {baseDir}: {ex.Message}");
                dir = null;
            }
        }

        if (dir is null)
        {
            AboutUpdateStatus.Text = string.Empty;
            LogDiag("update: no writable download directory");
            await ShowUpdateManualAsync(rel, "无法准备下载目录", Locale.T("本地数据目录和临时目录都不可写，请到 GitHub 发布页手动下载。"));
            return;
        }
        var file = System.IO.Path.Combine(dir, asset.Name);

        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MoonlightForPC/" + AppVersion.Current);

            var result = await DownloadAndVerifyInstallerAsync(http, asset.Url, file, expectedSha256, (read, total) =>
            {
                AboutUpdateStatus.Text = total > 0
                    ? LocalizeUpdateFormat("正在下载 {0}%（{1} / {2} MB）", $"{read * 100.0 / total:F0}", $"{read / 1048576.0:F1}", $"{total / 1048576.0:F1}")
                    : LocalizeUpdateFormat("正在下载 {0} MB", $"{read / 1048576.0:F1}");
            });

            if (result.Status == InstallerDownloadStatus.Incomplete)
            {
                DeleteUpdateDownload(dir, file);
                AboutUpdateStatus.Text = string.Empty;
                LogDiag($"update: incomplete {result.ReceivedBytes}/{result.ExpectedBytes} bytes");
                await ShowUpdateManualAsync(rel, "下载不完整",
                    LocalizeUpdateFormat("只收到 {0} MB / {1} MB，可能网络中断或被代理截断。安装包已删除，请重试或手动下载。", $"{result.ReceivedBytes / 1048576.0:F1}", $"{result.ExpectedBytes / 1048576.0:F1}"));
                return;
            }

            if (result.Status != InstallerDownloadStatus.Verified)
            {
                DeleteUpdateDownload(dir, file);
                AboutUpdateStatus.Text = string.Empty;
                LogDiag($"update: sha256 digest mismatch for {asset.Name}; install refused");
                await ShowUpdateManualAsync(rel, "安装包校验失败",
                    Locale.T("下载的安装包与 GitHub 返回的 SHA-256 摘要不一致，已拒绝运行。请重试，或到 GitHub 发布页手动下载并核对 SHA-256。"));
                return;
            }

            LogDiag($"update: sha256 verified for {asset.Name} ({result.ReceivedBytes} bytes)");
            AboutUpdateStatus.Text = Locale.T("下载完成，正在启动安装程序…");
        }
        catch (Exception ex)
        {
            DeleteUpdateDownload(dir, file);
            LogDiag($"update: download failed {ex.Message}");
            AboutUpdateStatus.Text = string.Empty;
            // 异常原文原样保留，只本地化其后的固定说明段。
            await ShowUpdateManualAsync(rel, "下载失败", ex.Message + "\n\n" + Locale.T("已停止自动安装。请重试，或到 GitHub 发布页手动下载。"));
            return;
        }

        // 只有下载完成且落盘 SHA-256 与 GitHub 摘要一致才会走到这里。
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DeleteUpdateDownload(dir, file);
            LogDiag($"update: launch failed {ex.Message}");
            AboutUpdateStatus.Text = string.Empty;
            await ShowUpdateManualAsync(rel, "无法启动安装程序", ex.Message + "\n\n" + Locale.T("请到 GitHub 发布页手动下载。"));
            return;
        }
        AboutUpdateStatus.Text = Locale.T("安装程序已启动");
    }

#endif
    private void DeleteResolutionButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResolutionBox.SelectedItem is not ComboBoxItem item ||
            item.Tag is not ValueTuple<int, int> res)
        {
            return;
        }

        var key = res.Item1 + "x" + res.Item2;
        if (!_settings.CustomResolutions.Contains(key))
        {
            PersistSettings("只能删除自定义分辨率");
            return;
        }

        _settings.CustomResolutions.Remove(key);
        ResolutionBox.Items.Remove(item);
        PersistSettings($"已删除自定义分辨率 {res.Item1}×{res.Item2}");
    }

    private void DeleteFpsButton_Click(object sender, RoutedEventArgs e)
    {
        if (FpsBox.SelectedItem is not ComboBoxItem item || item.Tag is not int fps)
        {
            return;
        }

        if (!_settings.CustomRefreshRates.Contains(fps))
        {
            PersistSettings("只能删除自定义刷新率");
            return;
        }

        _settings.CustomRefreshRates.Remove(fps);
        FpsBox.Items.Remove(item);
        PersistSettings($"已删除自定义刷新率 {fps} Hz");
    }

    private async void CustomResolutionButton_Click(object sender, RoutedEventArgs e)
    {
        var widthBox = new NumberBox
        {
            Header = "宽度",
            Minimum = 320,
            Maximum = 7680,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = _settings.Width > 0 ? _settings.Width : 1920,
        };

        var heightBox = new NumberBox
        {
            Header = "高度",
            Minimum = 200,
            Maximum = 4320,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = _settings.Height > 0 ? _settings.Height : 1080,
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 280 };
        panel.Children.Add(widthBox);
        panel.Children.Add(heightBox);

        var dialog = new ContentDialog
        {
            Title = "添加自定义分辨率",
            Content = panel,
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        if (await dialog.ShowLocalizedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        if (double.IsNaN(widthBox.Value) || double.IsNaN(heightBox.Value))
        {
            PersistSettings("自定义分辨率未填写");
            return;
        }

        var w = (int)Math.Round(widthBox.Value);
        var h = (int)Math.Round(heightBox.Value);

        if (w < 320 || h < 200 || w > 7680 || h > 4320)
        {
            PersistSettings("自定义分辨率超出范围（320×200 ~ 7680×4320）");
            return;
        }

        var key = w + "x" + h;
        if (!_settings.CustomResolutions.Contains(key))
        {
            _settings.CustomResolutions.Add(key);
            var item = new ComboBoxItem { Content = $"{w} × {h}", Tag = (w, h) };
            ResolutionBox.Items.Add(item);
            ResolutionBox.SelectedItem = item;
        }
        else
        {
            ControlWindow.SelectResolution(ResolutionBox, w, h);
        }

        PersistSettings($"已添加分辨率：{w} × {h}");
    }

    private void InitSettingsControls()
    {
        // 「本机分辨率」放在最前，Tag 为 (0,0)，选它时按当前显示器解析
        var nativeOption = new ComboBoxItem { Tag = (0, 0) };
        LanguageBindings.SetOption(nativeOption, "本机分辨率");
        ResolutionBox.Items.Add(nativeOption);

        foreach (var (width, height) in StreamSettings.Resolutions)
        {
            ResolutionBox.Items.Add(new ComboBoxItem { Content = $"{width} × {height}", Tag = (width, height) });
        }

        foreach (var custom in _settings.CustomResolutions)
        {
            var parts = custom.Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out var cw) && int.TryParse(parts[1], out var ch))
            {
                ResolutionBox.Items.Add(new ComboBoxItem { Content = $"{cw} × {ch}", Tag = (cw, ch) });
            }
        }

        foreach (var fps in StreamSettings.RefreshRates)
        {
            FpsBox.Items.Add(new ComboBoxItem { Content = $"{fps} Hz", Tag = fps });
        }

        foreach (var fps in _settings.CustomRefreshRates)
        {
            if (!StreamSettings.RefreshRates.Contains(fps))
            {
                FpsBox.Items.Add(new ComboBoxItem { Content = $"{fps} Hz", Tag = fps });
            }
        }

        _settingsReady = false;
        ControlWindow.SelectResolution(ResolutionBox, _settings.Width, _settings.Height);

        // 刷新率同样要按 Tag 找：自定义刷新率（如 165 Hz）不在内置数组里，
        // 直接用 Array.IndexOf 会返回 -1 而回退到 60，看起来像"设置被还原"。
        var fpsIndex = -1;
        for (var i = 0; i < FpsBox.Items.Count; i++)
        {
            if (FpsBox.Items[i] is ComboBoxItem fpsItem && fpsItem.Tag is int tagFps && tagFps == _settings.Fps)
            {
                fpsIndex = i;
                break;
            }
        }
        FpsBox.SelectedIndex = fpsIndex >= 0 ? fpsIndex : 1;                        // 默认 60

        AboutVersionText.Text = $"本体版本 v{AppVersion.Current}";

        BitrateBox.Value = Math.Clamp(_settings.BitrateKbps / 1000.0, 5, 1000);
        FileTransferMaxBox.Value = Math.Clamp(_settings.FileTransferMaxMb, 0, 1048576);
        FileTransferNotifySwitch.IsOn = _settings.FileTransferNotifySuccess;
        LogDirBox.Text = _settings.LogDir;
        FileTransferMaxText.Text = _settings.FileTransferMaxMb <= 0
            ? "不限制"
            : $"{_settings.FileTransferMaxMb} MB";
        PointerCaptureBox.SelectedIndex = _settings.PointerCaptureMode;
        MouseSensitivitySlider.Value = Math.Clamp(_settings.MouseSensitivity, 0.3, 2.0);
        MouseSensitivityText.Text = $"{_settings.MouseSensitivity:F2}×";
        CodecBox.SelectedIndex = Math.Clamp(_settings.Codec, 0, 4);
        HdrModeBox.SelectedIndex = Math.Clamp(_settings.HdrMode, 0, 2);
        WindowModeBox.SelectedIndex = _settings.FullScreen ? 1 : 0;
        SwapMouseSwitch.IsOn = _settings.SwapMouseButtons;
        ReverseScrollSwitch.IsOn = _settings.ReverseScroll;
        ClipboardImageSwitch.IsOn = _settings.ClipboardImageSync;

        if (_settings.BackdropKind >= 0 && _settings.BackdropKind <= 3)
        {
            BackdropBox.SelectedIndex = _settings.BackdropKind;
        }

        AppRowsBox.SelectedIndex = (_settings.AppCardRows == 1) ? 0 : 1;
        PerfOverlaySwitch.IsOn = _settings.ShowPerformanceOverlay;
        OverlayOpacitySlider.Value = Math.Clamp(_settings.OverlayOpacity * 100, 20, 100);
        OverlayOpacityText.Text = $"{OverlayOpacitySlider.Value:F0}%";
        OverlayPositionBox.SelectedIndex = Math.Clamp(_settings.OverlayPosition, 0, 5);
        KeepAwakeSwitch.IsOn = _settings.KeepAwake;
        GamepadSwitch.IsOn = _settings.GamepadEnabled;
        GamepadModeBox.SelectedIndex = Math.Clamp((int)(_settings.VirtualGamepadMode ?? GamepadMode.Auto), 0, (int)GamepadMode.DualSense);
        QuitAfterSwitch.IsOn = _settings.QuitAfterStream;
        EnableLoggingSwitch.IsOn = _settings.EnableLogging;
        LoggingEnabled = _settings.EnableLogging;
        SettingsPathText.Text = "配置文件：" + StreamSettings.FilePath;
        UpdateBitrateText();

        _settingsReady = true;

        // 材质和卡片行数要等窗口就绪后再应用：加载期间直接设 SystemBackdrop 会偶发 XAML 崩溃
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyBackdrop(_settings.BackdropKind);
            ApplyAppCardRows();
        });
    }

    private void ResolutionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || ResolutionBox.SelectedItem is not ComboBoxItem item ||
            item.Tag is not ValueTuple<int, int> resolution)
        {
            return;
        }

        _settings.Width = resolution.Item1;
        _settings.Height = resolution.Item2;

        // Tag=(0,0) 表示「本机分辨率」：取主屏物理分辨率（A 方案）
        if (_settings.Width <= 0 || _settings.Height <= 0)
        {
            var (nativeWidth, nativeHeight) = ScreenInfo.PrimaryPixels();
            _settings.Width = nativeWidth;
            _settings.Height = nativeHeight;
        }

        PersistSettings($"{_settings.Width}×{_settings.Height}");

        // 立刻生效：串流中直接把新分辨率/码率/全屏推给当前会话
        if (_streamWindow is { UsesPreset: false } streamWindow)
        {
            streamWindow.ApplyStreamSettings(_settings.Width, _settings.Height, _settings.BitrateKbps, _settings.FullScreen);
        }
    }

    private void FpsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || FpsBox.SelectedItem is not ComboBoxItem item || item.Tag is not int fps)
        {
            return;
        }

        _settings.Fps = fps;
        PersistSettings($"{_settings.Width}×{_settings.Height}@{fps}");
    }

    private void PointerCaptureBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || PointerCaptureBox.SelectedIndex < 0) return;
        _settings.PointerCaptureMode = PointerCaptureBox.SelectedIndex;
        PersistSettings($"光标捕获模式 {_settings.PointerCaptureMode}");
    }

    private void MouseSensitivitySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.MouseSensitivity = Math.Round(e.NewValue, 2);
        MouseSensitivityText.Text = $"{_settings.MouseSensitivity:F2}×";
        PersistSettings($"指针灵敏度 {_settings.MouseSensitivity:F2}×");
    }

    private void LogDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (LogDirBox is null || _settings is null)
        {
            return;
        }

        var value = (LogDirBox.Text ?? string.Empty).Trim();
        if (string.Equals(value, _settings.LogDir, StringComparison.Ordinal))
        {
            return;
        }

        _settings.LogDir = value;
        _settings.Save();

        try
        {
            Environment.SetEnvironmentVariable("ML_LOG_DIR", value.Length > 0 ? value : null);
        }
        catch
        {
        }

        LogDiag($"诊断日志目录：{(value.Length > 0 ? value : "(默认)")}");
    }

    private void FileTransferNotifySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (FileTransferNotifySwitch is null)
        {
            return;
        }

        _settings.FileTransferNotifySuccess = FileTransferNotifySwitch.IsOn;
        _settings.Save();
        LogDiag($"文件传输成功提示：{FileTransferNotifySwitch.IsOn}");
    }

    private void FileTransferMaxBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (double.IsNaN(e.NewValue))
        {
            return;
        }

        var mb = (int)Math.Clamp(e.NewValue, 0, 1048576);
        if (mb == _settings.FileTransferMaxMb)
        {
            return;
        }

        _settings.FileTransferMaxMb = mb;
        FileTransferMaxText.Text = mb <= 0 ? "不限制" : $"{mb} MB";
        _settings.Save();
        LogDiag($"文件传输上限：{mb} MB");
    }

    private void BitrateBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (!_settingsReady || double.IsNaN(e.NewValue))
        {
            return;
        }

        ApplyBitrate((int)Math.Round(e.NewValue) * 1000);
    }

    /// <summary>
    /// NumberBox 的 Value 要按 Enter 或失焦才提交。用户改完码率直接切页/关窗，
    /// ValueChanged 不触发，值就没保存 —— 打开设置页时看起来"被还原"。
    /// NumberBox 没有 TextChanged 事件，用 TextProperty 回调代替（输入即时落盘）。
    /// </summary>
    private void BitrateBox_TextPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        CommitBitrateFromText();
    }

    private void CommitBitrateFromText()
    {
        if (!_settingsReady)
        {
            return;
        }

        if (!double.TryParse(BitrateBox.Text, out var mbps) || mbps <= 0)
        {
            return;
        }

        var kbps = (int)Math.Round(Math.Clamp(mbps, 1, 1000)) * 1000;
        LogDiag($"码率提交：text={BitrateBox.Text} parsedMbps={mbps} kbps={kbps} current={_settings.BitrateKbps}");
        ApplyBitrate(kbps);
    }

    private void ApplyBitrate(int kbps)
    {
        var changed = kbps != _settings.BitrateKbps;
        _settings.BitrateKbps = kbps;
        UpdateBitrateText();
        if (changed)
        {
            if (_streamWindow is { UsesPreset: false } streamWindow)
            {
                streamWindow.ApplyStreamSettings(resolution: null, bitrate: kbps);
            }
            PersistSettings($"{kbps / 1000.0:F0} Mbps");
        }
    }

    private void CodecBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || CodecBox.SelectedIndex < 0)
        {
            return;
        }

        _settings.Codec = CodecBox.SelectedIndex;
        var name = CodecBox.SelectedIndex switch
        {
            1 => "H.264",
            2 => "HEVC",
            3 => "AV1（软件解码）",
            4 => "PyroWave（实验）",
            _ => "自动",
        };
        PersistSettings("编码：" + name);
    }

    private void HdrModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || HdrModeBox.SelectedIndex < 0)
        {
            return;
        }

        _settings.HdrMode = Math.Clamp(HdrModeBox.SelectedIndex, 0, 2);
        var name = _settings.HdrMode switch
        {
            1 => "HDR10（PQ）",
            2 => "HLG",
            _ => "关闭（SDR）",
        };
        PersistSettings("HDR：" + name);
    }

    private void CornerStyleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || CornerStyleBox.SelectedIndex < 0)
        {
            return;
        }

        _settings.OverlayCornerSingleLine = CornerStyleBox.SelectedIndex == 0;
        PersistSettings(_settings.OverlayCornerSingleLine ? "性能信息：四角单行" : "性能信息：四角多行");
    }

    private async void OverlayItemsButton_Click(object sender, RoutedEventArgs e)
    {
        var items = new (string Label, int Bit)[]
        {
            ("分辨率", 1 << 6),
            ("FPS", 1 << 0),
            ("编码格式", 1 << 1),
            ("解码耗时", 1 << 2),
            ("网络延迟", 1 << 3),
            ("丢包率", 1 << 4),
            ("码率", 1 << 5),
        };

        var panel = new StackPanel { Spacing = 8 };
        var boxes = new List<CheckBox>();

        foreach (var it in items)
        {
            var cb = new CheckBox
            {
                Content = it.Label,
                IsChecked = (_settings.OverlayItems & it.Bit) != 0,
                Tag = it.Bit,
            };
            boxes.Add(cb);
            panel.Children.Add(cb);
        }

        var dialog = new ContentDialog
        {
            Title = "性能信息显示项目",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        if (await dialog.ShowLocalizedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var mask = 0;
        foreach (var cb in boxes)
        {
            if (cb.IsChecked == true)
            {
                mask |= (int)cb.Tag!;
            }
        }

        _settings.OverlayItems = mask;
        PersistSettings($"性能信息项目：0x{mask:X}");
    }

    private void WindowModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || WindowModeBox.SelectedIndex < 0)
        {
            return;
        }

        _settings.FullScreen = WindowModeBox.SelectedIndex == 1;
        PersistSettings(WindowModeBox.SelectedIndex == 1 ? "窗口模式：全屏" : "窗口模式：窗口");
        if (_streamWindow is { UsesPreset: false } streamWindow)
        {
            streamWindow.ApplyStreamSettings(_settings.Width, _settings.Height, _settings.BitrateKbps, _settings.FullScreen);
        }
    }

    private void SwapMouseSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.SwapMouseButtons = SwapMouseSwitch.IsOn;
        PersistSettings(SwapMouseSwitch.IsOn ? "交换鼠标左右键：开" : "交换鼠标左右键：关");
    }

    private void ReverseScrollSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.ReverseScroll = ReverseScrollSwitch.IsOn;
        PersistSettings(ReverseScrollSwitch.IsOn ? "反转滚轮：开" : "反转滚轮：关");
    }

    private void ClipboardImageSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.ClipboardImageSync = ClipboardImageSwitch.IsOn;
        PersistSettings(ClipboardImageSwitch.IsOn ? "剪贴板图片：开" : "剪贴板图片：关");
    }

    private void PerfOverlaySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.ShowPerformanceOverlay = PerfOverlaySwitch.IsOn;
        PersistSettings(PerfOverlaySwitch.IsOn ? "显示性能信息：开" : "显示性能信息：关");
    }

    private void OverlayOpacitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (OverlayOpacityText is not null)
        {
            OverlayOpacityText.Text = $"{e.NewValue:F0}%";
        }

        if (!_settingsReady)
        {
            return;
        }

        _settings.OverlayOpacity = Math.Clamp(e.NewValue / 100.0, 0.2, 1.0);
        PersistSettings($"性能信息透明度：{e.NewValue:F0}%");
    }

    private void OverlayPositionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || OverlayPositionBox.SelectedIndex < 0)
        {
            return;
        }

        _settings.OverlayPosition = OverlayPositionBox.SelectedIndex;
        var names = new[] { "左上", "上中", "右上", "左下", "下中", "右下" };
        UpdateCornerRowVisibility();
        PersistSettings("性能信息位置：" + names[Math.Clamp(_settings.OverlayPosition, 0, names.Length - 1)]);
    }

    /// <summary>四角（0/2/3/5）才显示「四角单行/多行」选项。</summary>
    private void UpdateCornerRowVisibility()
    {
        var idx = OverlayPositionBox.SelectedIndex;
        var isCorner = idx == 0 || idx == 2 || idx == 3 || idx == 5;
        CornerRow.Visibility = isCorner ? Visibility.Visible : Visibility.Collapsed;
    }
    private void KeepAwakeSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.KeepAwake = KeepAwakeSwitch.IsOn;
        PersistSettings(KeepAwakeSwitch.IsOn ? "保持屏幕常亮：开" : "保持屏幕常亮：关");
    }

    /// <summary>
    /// 统一的手柄支持开关（Xbox / XInput 与 PlayStation 手柄共用，DualSense 开关同时覆盖 DualShock 等）。
    /// 只在本次保存设置；正在进行的串流使用启动时的快照，下次开始串流生效。
    /// 自动识别仍由虚拟手柄类型下拉框负责；振动测试按钮与游戏手柄类型选择不受影响。
    /// </summary>
    private void GamepadSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady || GamepadSwitch is null)
        {
            return;
        }

        _settings.GamepadEnabled = GamepadSwitch.IsOn;
        PersistSettings(GamepadSwitch.IsOn ? "手柄支持：开（下次串流生效）" : "手柄支持：关（下次串流生效）");
    }

    private void GamepadModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || GamepadModeBox.SelectedIndex < 0)
        {
            return;
        }

        // 下拉顺序与 GamepadMode 枚举一致：0 自动识别 / 1 Xbox 360 / 2 DualShock 4 / 3 DualSense。
        // 写入新偏好后即以新偏好为准（旧 DualSenseAsXboxMode 字段仅作迁移来源，不再回写）；持久化，下次开始串流生效。
        var mode = (GamepadMode)Math.Clamp(GamepadModeBox.SelectedIndex, 0, (int)GamepadMode.DualSense);
        _settings.VirtualGamepadMode = mode;
        var name = mode switch
        {
            GamepadMode.Xbox360 => "Xbox 360",
            GamepadMode.DualShock4 => "DualShock 4 (DS4)",
            GamepadMode.DualSense => "DualSense (DS5)",
            _ => "自动识别",
        };
        PersistSettings($"虚拟手柄类型：{name}（下次串流生效）");
    }

    /// <summary>设置页「测试手柄震动」：本地短震自测（仅 UI 线程）；执行期间禁用按钮，异常只写入结果文本。</summary>
    private async void TestDualSenseRumbleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rumbleTestRunning)
        {
            return;
        }

        // 本机串流（含上一个串流窗口的清理阶段）会占用 SDL 手柄层：此时不做本地测试，避免互相干扰
        if (_streamWindow is not null)
        {
            TestDualSenseRumbleText.Text = "正在串流，暂时无法测试手柄震动；请先结束串流后再试。";
            LogDiag("rumble-test: 已跳过（本机串流进行中）");
            return;
        }

        _rumbleTestRunning = true;
        TestDualSenseRumbleButton.IsEnabled = false;
        TestDualSenseRumbleText.Text = "正在测试手柄震动…";
        LogDiag("rumble-test: 开始");
        try
        {
            // 由 GamepadInput 执行本地 SDL 短震（不发往主机）；await 期间按钮保持禁用，UI 仍可响应
            var result = await GamepadInput.TestDualSenseRumbleAsync();
            TestDualSenseRumbleText.Text = string.IsNullOrWhiteSpace(result) ? "手柄震动测试结束。" : result;
            LogDiag($"rumble-test: 结束 result={result}");
        }
        catch (Exception ex)
        {
            TestDualSenseRumbleText.Text = "手柄震动测试失败：" + ex.Message;
            LogDiag($"rumble-test: 异常 {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            _rumbleTestRunning = false;
            if (TestDualSenseRumbleButton is not null)
            {
                TestDualSenseRumbleButton.IsEnabled = true;
            }
        }
    }

    private void QuitAfterSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.QuitAfterStream = QuitAfterSwitch.IsOn;
        PersistSettings(QuitAfterSwitch.IsOn ? "串流结束后退出应用：开" : "串流结束后退出应用：关");
    }

    private void EnableLoggingSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.EnableLogging = EnableLoggingSwitch.IsOn;
        LoggingEnabled = EnableLoggingSwitch.IsOn;
        PersistSettings(EnableLoggingSwitch.IsOn ? "诊断日志：开" : "诊断日志：关");
    }

    private void UpdateBitrateText()
    {
        if (BitrateText is not null)
        {
            BitrateText.Text = $"{BitrateBox.Value:F0} Mbps";
        }
    }

    /// <summary>主窗口上弹一个错误对话框（串流重连失败等场景用）。</summary>
    public async System.Threading.Tasks.Task ShowErrorAsync(string title, string message)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "知道了",
                XamlRoot = RootGrid.XamlRoot,
            };

            await dialog.ShowLocalizedAsync();
        }
        catch
        {
            // 弹不出来就算了，别把异常抛到 UI 线程
        }
    }

    private void PersistSettings(string summary)
    {
        _settings.Save();
        _lastSettingsSummary = summary;
        SettingsStatusText.Text = $"已保存：{Locale.T(summary)}";
        LogDiag($"设置保存：{summary} | res={_settings.Width}x{_settings.Height} fps={_settings.Fps} bitrate={_settings.BitrateKbps} codec={_settings.Codec}");
    }

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new StreamSettings();

        _settingsReady = false;
        ControlWindow.SelectResolution(ResolutionBox, defaults.Width, defaults.Height);
        FpsBox.SelectedIndex = 1;           // 60
        BitrateBox.Value = defaults.BitrateKbps / 1000.0;
        CodecBox.SelectedIndex = 0;         // 自动
        WindowModeBox.SelectedIndex = 0;    // 窗口
        SwapMouseSwitch.IsOn = defaults.SwapMouseButtons;
        AppRowsBox.SelectedIndex = defaults.AppCardRows == 1 ? 0 : 1;
        ReverseScrollSwitch.IsOn = defaults.ReverseScroll;
        ClipboardImageSwitch.IsOn = defaults.ClipboardImageSync;
        PerfOverlaySwitch.IsOn = defaults.ShowPerformanceOverlay;
        FileTransferMaxBox.Value = defaults.FileTransferMaxMb;
        FileTransferNotifySwitch.IsOn = defaults.FileTransferNotifySuccess;
        OverlayOpacitySlider.Value = defaults.OverlayOpacity * 100;
        OverlayPositionBox.SelectedIndex = 0;
        KeepAwakeSwitch.IsOn = defaults.KeepAwake;
        GamepadSwitch.IsOn = defaults.GamepadEnabled;
        GamepadModeBox.SelectedIndex = (int)(defaults.VirtualGamepadMode ?? GamepadMode.Auto);
        QuitAfterSwitch.IsOn = defaults.QuitAfterStream;
        _settingsReady = true;

        _settings.Width = defaults.Width;
        _settings.Height = defaults.Height;
        _settings.Fps = defaults.Fps;
        _settings.BitrateKbps = defaults.BitrateKbps;
        _settings.Codec = defaults.Codec;
        _settings.FullScreen = defaults.FullScreen;
        _settings.SwapMouseButtons = defaults.SwapMouseButtons;
        _settings.AbsoluteMouse = defaults.AbsoluteMouse;
        _settings.PointerCaptureMode = defaults.PointerCaptureMode;
        _settings.MouseSensitivity = defaults.MouseSensitivity;
        _settings.ReverseScroll = defaults.ReverseScroll;
        _settings.ClipboardImageSync = defaults.ClipboardImageSync;
        _settings.AppCardRows = defaults.AppCardRows;
        _settings.ShowPerformanceOverlay = defaults.ShowPerformanceOverlay;
        _settings.FileTransferMaxMb = defaults.FileTransferMaxMb;
        _settings.FileTransferNotifySuccess = defaults.FileTransferNotifySuccess;
        _settings.HideRemoteCursor = defaults.HideRemoteCursor;
        _settings.OverlayOpacity = defaults.OverlayOpacity;
        _settings.OverlayPosition = defaults.OverlayPosition;
        _settings.KeepAwake = defaults.KeepAwake;
        _settings.GamepadEnabled = defaults.GamepadEnabled;
        _settings.VirtualGamepadMode = defaults.VirtualGamepadMode ?? GamepadMode.Auto;
        _settings.DualSenseAsXboxMode = defaults.DualSenseAsXboxMode;   // 清除旧布尔迁移来源，保持配置干净
        _settings.QuitAfterStream = defaults.QuitAfterStream;
        _settings.Save();

        UpdateBitrateText();
        _lastSettingsSummary = null;
        SettingsStatusText.Text = $"已恢复默认：{defaults}";
    }

    /// <summary>保存后如果正开着串流，关掉它并用新参数重开（参数只在建连时读取）。</summary>
    // ---------------- 配对（/pair，Sunshine 兼容） ----------------

    /// <summary>右上角「配对电脑」：弹出模态对话框（主界面此时不可操作），填 IP/端口后开始配对。</summary>
    /// <summary>侧边栏「配对电脑」入口。</summary>
    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem item && (item.Tag as string) == "pair")
        {
            // 配对不是页面：点完把选中项退回「电脑」，避免高亮停在配对上
            if (Nav.MenuItems.Count > 0 && Nav.MenuItems[0] is NavigationViewItem first)
            {
                Nav.SelectedItem = first;
            }

            _ = StartPairingAsync();
        }
    }

    private async System.Threading.Tasks.Task StartPairingAsync(string initialHost = "", int initialPort = 47989)
    {
        initialHost = initialHost.Trim();
        initialPort = initialPort is > 6 and <= 65535 ? initialPort : 47989;
        var ipBox = new TextBox
        {
            Header = "IP / 主机名",
            Text = initialHost,
            PlaceholderText = "例如 192.168.1.100 或 mycomputer.top",
        };
        var portBox = new TextBox
        {
            Header = "端口",
            Text = initialPort.ToString(),
            PlaceholderText = "HTTP 端口，HTTPS 会自动取 -5",
        };
        var status = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap,
            Text = initialHost.Length > 0
                ? "已填入局域网发现的设备。点「连接」后，请在主机的网页输入弹出的 PIN。"
                : "点「连接」后，请在主机的网页（https://<IP>:47990）输入弹出的 PIN。",
        };

        // 两个区域放在同一个 Content 里切换（复用界面，不换 Content）
        var inputSection = new StackPanel { Spacing = 12 };
        inputSection.Children.Add(ipBox);
        inputSection.Children.Add(portBox);
        inputSection.Children.Add(status);

        // 等待配对屏：大字 PIN + 主机网页地址，默认隐藏，点连接后滑入
        var pinText = new TextBlock
        {
            FontSize = 56,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsTextSelectionEnabled = true,
            Text = "----",
        };
        var pinHint = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Text = string.Empty,
        };
        pinHint.Tag = "LocalizedStatus";
        var waitSlide = new TranslateTransform();
        var waitSection = new StackPanel
        {
            Spacing = 16,
            Visibility = Visibility.Collapsed,
            RenderTransform = waitSlide,
            VerticalAlignment = VerticalAlignment.Center,
        };
        waitSection.Children.Add(pinText);
        waitSection.Children.Add(pinHint);

        // Grid 叠放两屏，宽度固定；高度固定为输入屏的自然高度（首次加载时量一次），
        // 切到 PIN 屏时对话框不会变高变矮
        var panel = new Grid { Width = 420 };
        panel.Children.Add(inputSection);
        panel.Children.Add(waitSection);

        var heightLocked = false;
        inputSection.Loaded += (_, _) =>
        {
            if (heightLocked || inputSection.ActualHeight <= 0)
            {
                return;
            }

            heightLocked = true;
            panel.MinHeight = inputSection.ActualHeight;
        };
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(inputSection, 0);
        Grid.SetRow(waitSection, 0);

        // 滑入：wait 区域从右侧 48px 位移归零
        void SlideIn(FrameworkElement element, TranslateTransform transform)
        {
            element.Visibility = Visibility.Visible;
            transform.X = 48;
            var storyboard = new Storyboard();
            var animation = new DoubleAnimation
            {
                From = 48,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(220),
                EnableDependentAnimation = true,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, transform);
            Storyboard.SetTargetProperty(animation, "X");
            storyboard.Children.Add(animation);
            storyboard.Begin();
        }

        var dialog = new ContentDialog
        {
            Title = "配对电脑",
            Content = panel,
            PrimaryButtonText = "连接",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };

        // 配对要等主机网页输 PIN，可能几十秒。用 token 让「取消」能真正中断等待：
        // 否则 PrimaryButtonClick 里的 deferral 会把对话框钉住，点取消也关不掉。
        var pairingCts = new CancellationTokenSource();
        var pairingInProgress = false;
        var currentPairingPin = string.Empty;

        // 指纹缺失/不匹配时，只有用户明确点过「安全修复指纹（需 PIN）」或「重新配对（需 PIN）」，
        // 才允许对那一台（地址+端口）走 PIN 配对；改地址/端口、开始配对或失败后立即失效。
        string? explicitRepairKey = null;
        void ClearExplicitRepair()
        {
            if (explicitRepairKey is not null)
            {
                explicitRepairKey = null;
                dialog.PrimaryButtonText = "连接";
            }
        }

        ipBox.TextChanged += (_, _) => ClearExplicitRepair();
        portBox.TextChanged += (_, _) => ClearExplicitRepair();

        dialog.CloseButtonClick += (_, _) =>
        {
            pairingCts.Cancel();
            // 取消只中断本次配对；客户端证书/私钥/uniqueid 是所有主机共用的身份，
            // 绝不在这里删除或作废（否则其他已配对主机会全部变成"未配对"）。
            ClearExplicitRepair();
            dialog.Hide();   // 取消即关闭：deferral 期间对话框按钮会被禁用，这里不用 deferral
        };

        // 对话框以任何方式关闭（取消按钮 / Esc / 代码 Hide）都取消这次配对流程：
        // 之后异步返回的 hostname / probe / Pairing 结果一律不再继续配对、也不再写入电脑记录。
        dialog.Closed += (_, _) => pairingCts.Cancel();

        dialog.PrimaryButtonClick += (sender, args) =>
        {
            // 配对要等主机网页输 PIN，可能几十秒。用 args.Cancel 阻止"点完就关"，
            // 但**不拿 deferral**——deferral 期间 ContentDialog 会禁用所有按钮，取消就点不动了。
            args.Cancel = true;

            // 已经在配对中：不要再发起一次。每次点连接都会在主机上挂一个新的 PIN 会话，
            // 几次之后主机直接 429 Too many pending pairing requests。
            if (pairingInProgress)
            {
                status.Text = $"正在配对中（PIN {currentPairingPin}）—— 请到主机网页输入这个 PIN，不要再点「连接」。";
                return;
            }

            var host = ipBox.Text.Trim();
            var port = int.TryParse(portBox.Text.Trim(), out var parsed) && parsed > 6 ? parsed : 47989;

            if (host.Length == 0)
            {
                status.Text = "请先填 IP 或主机名。";
                return;
            }

            // 只有用户针对当前这台主机明确点过修复/重配，才跳过探测直接走 PIN 配对；
            // 这个确认只认一次（失败或改了地址要重新来过）。
            var confirmedRepair = explicitRepairKey is not null &&
                                  string.Equals(explicitRepairKey, PairKey(host, port), StringComparison.OrdinalIgnoreCase);
            explicitRepairKey = null;

            ipBox.IsEnabled = false;
            portBox.IsEnabled = false;
            _ = RunPairingUiAsync(host, port, confirmedRepair);
        };

        static string PairKey(string host, int port) => $"{host.Trim()}|{port}";

        async Task RunPairingUiAsync(string host, int port, bool confirmedRepair)
        {
            pairingInProgress = true;
            var succeeded = false;
            string? pairedServerCertPem = null;
            string? probeVerifiedPin = null;   // probe.Success 时实际校验通过的指纹（持久记录或临时借用的唯一旧指纹）
            try
            {
                // 真配对状态 = 主机是否接受本机的客户端证书。明文 HTTP 的 <PairStatus> 不可靠：
                // 同一台主机会在证书 HTTPS 请求里返回 1、在明文请求里返回 0（按 uniqueid 查不到就报 0），
                // 所以直接拿证书访问需要认证的 /applist 来验真。
                var httpsPort = port > 5 ? port - 5 : 47984;   // 用户在对话框里填的是 HTTP 端口（47989）

                var enteredPinPairing = false;
                if (!confirmedRepair)
                {
                    status.Text = "正在检查配对状态…";

                    // 同一台电脑换了 IP/别名：新地址在 hosts.json 里没有指纹，而 pinning 是"没有 pin 一律拒绝"，
                    // 直接探会被当成没配对。先用明文 /serverinfo 的 hostname 找一个**唯一**的旧指纹，
                    // 只作为这一次探测的临时 pin（NativeTls.TryGet 的 expectedPin）：不写 hosts.json、
                    // 不写全局覆盖，所以不会串到并发请求、后续配对阶段或别的同名主机上。
                    string? temporaryPin = null;
                    var storedPin = HostStore.GetServerCertFingerprint(_hosts, host, port);
                    var hasStoredPin = storedPin.Length > 0;
                    var probedHostname = hasStoredPin ? null : await HostApi.GetHostnameAsync(host, port);
                    if (pairingCts.IsCancellationRequested)
                    {
                        // 等 /serverinfo 期间用户已取消/关闭对话框：不探测、不配对、不写入
                        throw new OperationCanceledException(pairingCts.Token);
                    }

                    if (!hasStoredPin)
                    {
                        temporaryPin = FindTemporaryProbePin(host, port, probedHostname);
                    }

                    // 已知主机：地址/备选地址命中，或者（用户填的/对端自报的）主机名和列表里的条目同名。
                    var knownHost = hasStoredPin || IsKnownHost(host, port, probedHostname);

                    var probe = await Task.Run(() => HostApi.GetAppList(host, httpsPort, temporaryPin));
                    if (pairingCts.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(pairingCts.Token);
                    }

                    PairingLog($"pair: 证书验真 success={probe.Success} status={probe.Status} https={httpsPort} known={knownHost} " +
                               $"tempFp={(temporaryPin is null ? "none" : temporaryPin[..Math.Min(12, temporaryPin.Length)] + "…")} " +
                               $"msg={probe.Message} detail={probe.Detail}");

                    if (probe.Success)
                    {
                        status.Text = "这台电脑已经配过对，直接更新地址即可。";
                        succeeded = true;
                        // 这次探测成功，说明对端证书确实等于这个指纹：持久记录，或仅本次借用的唯一旧指纹。
                        // 只有它才会交给 HostStore 用于按"已验证指纹 + 端口"合并别名/记录指纹；
                        // 不会把对端此刻出示的证书当成新指纹信任。
                        probeVerifiedPin = temporaryPin ?? (hasStoredPin ? storedPin : null);
                    }
                    else if (probe.Status == AppListStatus.Unpaired401)
                    {
                        // 主机在线、主机证书指纹校验通过，主机明确回 401（不认这个客户端证书）：
                        // 已知主机只有"真 401"才走重新配对；新主机也照常走首次配对（都要在主机网页输 PIN）。
                        enteredPinPairing = await EnterPinPairingAsync(host, port, knownHost);
                    }
                    else if (probe.Status == AppListStatus.PinMissing && !knownHost)
                    {
                        // 新主机首次配对：本来就没有可校验的旧指纹。走完整 PIN 配对，
                        // 只有 PIN 挑战验证通过（Pairing 内部校验服务器签名 + PIN 哈希）才记录主机指纹。
                        enteredPinPairing = await EnterPinPairingAsync(host, port, knownHost: false);
                    }
                    else if (probe.Status == AppListStatus.ClientIdentityError)
                    {
                        var (hasCertFile, hasKeyFile) = ProbeLocalClientIdentityFiles();
                        if (!hasCertFile && !hasKeyFile && !knownHost)
                        {
                            // 全新安装的首次配对：本机完全没有客户端证书/私钥，也不是已知主机，
                            // 探测必然报"本机证书不可用"，不能因此卡死。继续走完整 PIN 配对
                            //（Pairing 会生成新证书 + 新 uid 成组写入；主机证书指纹仍只在 PIN 挑战验证通过后才记录）。
                            PairingLog("pair: 本机还没有客户端证书/私钥（新主机首次配对），继续 PIN 配对");
                            enteredPinPairing = await EnterPinPairingAsync(host, port, knownHost: false);
                        }
                        else if (!hasCertFile && !hasKeyFile)
                        {
                            // 已知主机但本机凭据缺失：不自动进入 PIN 配对，必须用户明确确认后才走 PIN 配对。
                            explicitRepairKey = PairKey(host, port);
                            dialog.PrimaryButtonText = "重新配对（需 PIN）";
                            status.Text = "本机缺少客户端证书/私钥，无法确认这台已知电脑的身份，所以不会自动配对。\n" +
                                          "点「重新配对（需 PIN）」后，在主机网页（https://" + host + ":" + (port + 1) +
                                          "）输入弹出的 PIN 完成配对；配对成功才会记录指纹。";
                            PairingLog("pair: 已知主机但本机缺少客户端证书/私钥，不自动配对，等待用户显式确认");
                        }
                        else
                        {
                            // 证书/私钥只有一半（残缺），或两个都在但读不出来（损坏/不匹配）：
                            // 绝不自动重新配对，也不删除、不覆盖原共享身份文件。
                            status.Text = probe.Message +
                                          "\n本机的客户端证书/私钥缺失一半或不可用；为保护共享配对身份，不会自动重新配对，也不会删除或覆盖原文件。";
                            PairingLog($"pair: 本机客户端证书残缺/不可用（hasCert={hasCertFile} hasKey={hasKeyFile}），不自动配对");
                        }
                    }
                    else if (probe.Status == AppListStatus.PinMissing)
                    {
                        // 无 pin 旧主机（地址已在列表里，只是没有指纹）：属于指纹异常，绝不自动配对，也不信任对端此刻的证书。
                        // 只说明原因；用户明确点了「安全修复指纹（需 PIN）」才会进入 PIN 配对，
                        // 配对成功（PIN 挑战验证过主机证书）后才由 AddHostAfterPairingAsync 记录新指纹。
                        explicitRepairKey = PairKey(host, port);
                        dialog.PrimaryButtonText = "安全修复指纹（需 PIN）";
                        status.Text = "这台电脑还没有记录主机证书指纹，无法确认它的身份，所以不会自动配对。\n" +
                                      "点「安全修复指纹（需 PIN）」后，在主机网页（https://" + host + ":" + (port + 1) +
                                      "）输入弹出的 PIN；配对成功后才会记录新指纹。";
                        PairingLog($"pair: 指纹异常（{probe.Status}），不自动配对，等待用户显式确认修复");
                    }
                    else if (probe.Status == AppListStatus.PinMismatch && !hasStoredPin)
                    {
                        // 这个地址本身没有持久 pin，只是本次探测临时借用了同名旧主机的指纹，结果不匹配：
                        // 可能确实是另一台同名机器。绝不自动配对；用户明确确认后可按这台地址自己走 PIN 重配
                        //（PairAsync 对该地址无已存指纹冲突；成功后按新指纹新建条目，不会覆盖旧主机的 pin）。
                        explicitRepairKey = PairKey(host, port);
                        dialog.PrimaryButtonText = "重新配对（需 PIN）";
                        status.Text = "这个地址出示的主机证书和同名旧主机记录的指纹不一致：可能连到了另一台同名机器，或这台主机换了证书。\n" +
                                      "出于安全不会自动配对，也不会自动信任新指纹。只有确认这就是你要添加/重配的主机，才点「重新配对（需 PIN）」并到主机网页输入弹出的 PIN。";
                        PairingLog($"pair: 临时旧指纹校验不匹配（{probe.Status}），不自动配对，等待用户显式确认");
                    }
                    else if (probe.Status == AppListStatus.PinMismatch)
                    {
                        // 这台地址在本机已记录了持久指纹，但主机出示的证书与它不一致（可能连到别的机器，或主机重装了）：
                        // 绝不自动配对、不信任新指纹；也不在这里原地重配（Pairing 会拒绝覆盖已存指纹）。
                        // 确认是同一台主机重装/换证书时，先删除这台电脑的本地记录（只删记录，不动共享身份）再重新配对。
                        status.Text = "主机出示的证书和本机记录的指纹不一致：可能连到了另一台机器（同名/端口映射），或主机重装了。\n" +
                                      "出于安全不会自动配对，也不会自动信任新指纹。如果确认这就是那台主机且确实重装了/换了证书，请先在电脑卡片上删除这台电脑的本地记录（只删记录，不会删除共享配对身份），再用「配对电脑」凭主机 PIN 重新配对。";
                        PairingLog($"pair: 已存指纹与主机证书不匹配（{probe.Status}），不自动配对，也不原地重配");
                    }
                    else
                    {
                        // 网络/TLS 握手/其它主机错误/响应异常：只报错，绝不自动进入配对。
                        status.Text = probe.Message;
                        PairingLog($"pair: 探测失败（{probe.Status}），不自动配对：{probe.Detail}");
                    }
                }
                else
                {
                    // 用户已明确确认对这台主机走 PIN 修复/重配（无 pin 旧主机或指纹不匹配）。
                    PairingLog($"pair: 用户显式确认修复/重配 {host}:{port}，进入 PIN 配对");
                    enteredPinPairing = await EnterPinPairingAsync(host, port, knownHost: true);
                }

                if (enteredPinPairing && !succeeded)
                {
                    // 配对失败：退回输入屏，允许改地址/重试（失败原因已在 EnterPinPairingAsync 里写进 status）
                    waitSection.Visibility = Visibility.Collapsed;
                    inputSection.Visibility = Visibility.Visible;
                    dialog.PrimaryButtonText = "连接";
                    dialog.IsPrimaryButtonEnabled = true;
                }
            }
            catch (OperationCanceledException)
            {
                PairingLog("配对对话框已取消");
            }
            catch (Exception ex)
            {
                succeeded = false;
                status.Text = "配对检查失败：" + ex.Message;
                PairingLog(status.Text);
            }
            finally
            {
                pairingInProgress = false;
                if (pairingCts.IsCancellationRequested)
                {
                    // 已取消/已关闭：异步返回后什么都不做（尤其不写 hosts.json、不隐藏/改动对话框）
                    PairingLog("配对流程已取消/对话框已关闭，忽略后续结果与写入");
                    ipBox.IsEnabled = true;
                    portBox.IsEnabled = true;
                }
                else if (succeeded)
                {
                    // 写电脑记录前再确认一次取消状态；AddHostAfterPairingAsync 里等完 hostname 也会再查 token。
                    dialog.IsPrimaryButtonEnabled = false;
                    try
                    {
                        await AddHostAfterPairingAsync(host, port, pairedServerCertPem, probeVerifiedPin, pairingCts.Token);
                        if (!pairingCts.IsCancellationRequested)
                        {
                            dialog.Hide();
                        }
                    }
                    catch (Exception ex)
                    {
                        PairingLog($"host list 更新失败 {host}:{port}：{ex.Message}");
                        status.Text = "已通过主机验证，但无法保存电脑：" + ex.Message;
                        waitSection.Visibility = Visibility.Collapsed;
                        inputSection.Visibility = Visibility.Visible;
                        ipBox.IsEnabled = portBox.IsEnabled = dialog.IsPrimaryButtonEnabled = true;
                        dialog.PrimaryButtonText = "连接";
                    }
                }
                else
                {
                    ipBox.IsEnabled = true;
                    portBox.IsEnabled = true;
                }
            }

            async Task<bool> EnterPinPairingAsync(string targetHost, int targetPort, bool knownHost)
            {
                if (pairingCts.IsCancellationRequested)
                {
                    throw new OperationCanceledException(pairingCts.Token);
                }

                var pin = RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
                currentPairingPin = pin;

                // 切到「等待配对」：输入区收起、PIN 大字滑入，连接按钮变等待态且不可点
                pinText.Text = pin;
                pinHint.Text = knownHost
                    ? $"这台电脑在列表里，但主机当前不认这个客户端证书（或主机指纹需要显式修复）。\n请在主机网页输入这个 PIN：https://{targetHost}:{targetPort + 1}"
                    : $"请在主机网页输入这个 PIN：https://{targetHost}:{targetPort + 1}";
                inputSection.Visibility = Visibility.Collapsed;
                SlideIn(waitSection, waitSlide);
                dialog.PrimaryButtonText = "等待配对…";
                dialog.IsPrimaryButtonEnabled = false;

                var (success, message, serverCertPem) = await RunPairingAsync(targetHost, pin, targetPort, pairingCts.Token);
                if (pairingCts.IsCancellationRequested)
                {
                    // 取消/关闭对话框之后才返回的配对结果：不记为成功、不写电脑记录、不改动界面
                    PairingLog("配对结果返回时已取消/关闭对话框，忽略本次结果");
                    return false;
                }

                if (success)
                {
                    succeeded = true;
                    pairedServerCertPem = serverCertPem;
                }
                else
                {
                    status.Text = $"配对失败：{message}";
                }

                return true;
            }
        }

        await dialog.ShowLocalizedAsync();
    }

    /// <summary>
    /// 同一台电脑换了 IP/别名时，新地址在 hosts.json 里没有指纹。用明文 /serverinfo 拿到的 hostname，
    /// 在列表里找同端口、同名的旧条目，把它的指纹作为**这一次探测**的临时 pin。
    ///
    /// 安全约束：
    ///   - 只认"唯一指纹"：同名条目有多个不同指纹时无法确定是哪台机器，不借用（交给显式 PIN 修复）；
    ///   - 地址已在列表里但缺 pin 的旧主机不借用别人的指纹，必须走显式安全修复；
    ///   - 只返回值给本次探测（NativeTls.TryGet 的 expectedPin），不写 hosts.json、不写全局 PinOverride；
    ///   - 即使借错了：指纹不匹配会让探测返回 PinMismatch，不会自动配对，更不会自动信任新指纹。
    /// </summary>
    private string? FindTemporaryProbePin(string host, int httpPort, string? probedHostname)
    {
        try
        {
            if (HostStore.GetServerCertFingerprint(_hosts, host, httpPort).Length > 0)
            {
                return null;   // 已有按地址/备选地址记录的持久指纹
            }

            if (HostStore.FindByAddress(_hosts, host, httpPort) is not null)
            {
                // 这台地址本身就在列表里，只是没有指纹（升级前的老记录）→ 显式 PIN 修复，不借同名条目的 pin
                return null;
            }

            if (string.IsNullOrWhiteSpace(probedHostname))
            {
                return null;
            }

            var hostname = probedHostname.Trim();
            var pins = _hosts
                .Where(h => h.Port == httpPort &&
                            !string.IsNullOrWhiteSpace(h.Name) &&
                            !string.IsNullOrWhiteSpace(h.ServerCertSha256) &&
                            string.Equals(h.Name.Trim(), hostname, StringComparison.OrdinalIgnoreCase))
                .Select(h => h.ServerCertSha256.Trim().ToLowerInvariant())
                .Where(pin => pin.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (pins.Count != 1)
            {
                if (pins.Count > 1)
                {
                    PairingLog($"换 IP：hostname={hostname} 对应 {pins.Count} 个不同指纹（同名主机），不借用临时 pin，改走显式 PIN 修复");
                }

                return null;
            }

            // pins 已过滤掉空白并规范化，且 count==1 → 一定是非空指纹；
            // 空串在 NativeTls.TryGet 里表示"本次不校验对端"，这里绝不会传出空串。
            PairingLog($"换 IP：{host}（hostname={hostname}）探测时临时沿用旧证书指纹（仅本次探测，不写全局覆盖）");
            return pins[0];
        }
        catch (Exception ex)
        {
            PairingLog($"旧指纹查找失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 输入的主机是否已经在电脑列表里：地址/备选地址命中，或者输入的名字 / 对端自报的 hostname
    /// 与某台已记录主机的名字相同（同 IP 不同端口是不同机器，所以必须同 HTTP 端口）。
    /// </summary>
    private bool IsKnownHost(string host, int httpPort, string? probedHostname)
    {
        if (HostStore.FindByAddress(_hosts, host, httpPort) is not null)
        {
            return true;
        }

        bool NameMatches(HostEntry entry, string? name) =>
            !string.IsNullOrWhiteSpace(name) &&
            !string.IsNullOrWhiteSpace(entry.Name) &&
            string.Equals(entry.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);

        return _hosts.Any(h => h.Port == httpPort &&
                               (NameMatches(h, host) || NameMatches(h, probedHostname)));
    }

    /// <summary>
    /// 本机客户端证书/私钥文件是否存在（只判断存在性，不读取内容）。
    /// 用于区分三种情况：
    ///   - 两个都不存在：全新安装还没有凭据 → 未知主机可继续首次 PIN 配对；已知主机必须用户显式确认；
    ///   - 只有一个存在：残缺 → 绝不自动重配，也不删改原文件；
    ///   - 两个都在：由原生 TLS 加载结果判断是否损坏/不匹配（损坏同样不自动重配）。
    /// </summary>
    private static (bool HasCertFile, bool HasKeyFile) ProbeLocalClientIdentityFiles()
    {
        try
        {
            return (System.IO.File.Exists(CredStore.CrtPath), System.IO.File.Exists(CredStore.KeyPath));
        }
        catch
        {
            // 连路径都取不到：按"状态不明、有残留"处理，绝不自动重配
            return (true, false);
        }
    }

    /// <summary>
    /// 配对/验真成功后把这台电脑写进 hosts.json，并重建卡片（显示名优先用主机自己报的 hostname）。
    /// 同时记录主机证书指纹：同一个域名/端口后面可能挂不同机器（FRP 映射），连接时要校验。
    /// </summary>
    /// <param name="serverCertPem">刚完成 PIN 配对时 Pairing 返回的服务器证书（已经过 PIN 挑战验证）。</param>
    /// <param name="verifiedPin">
    /// 已配对探测成功时实际用于校验对端的指纹：hosts.json 里的持久记录，或本次探测临时借用的唯一旧指纹。
    /// 它已经通过了严格指纹校验，才会用于按"指纹 + 端口"合并别名/记录指纹。
    /// </param>
    private async Task AddHostAfterPairingAsync(
        string address, int port = 47989, string? serverCertPem = null, string? verifiedPin = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        // 主机指纹只信任两种来源：
        //   1) 刚完成 PIN 配对：CertFingerprint(serverCertPem)（服务器证书由 PIN 挑战验证过）；
        //   2) 已配对探测成功：上面提到的 verifiedPin（严格校验过对端证书）。
        // 探测失败时对端"此刻出示的证书"绝不会被拿来当新指纹。
        // 统一规范化成 64 位小写 hex；不合法的旧记录值不传给 HostStore（避免它抛参数异常）。
        var fp = NormalizeFingerprint(CertFingerprint(serverCertPem));
        if (fp.Length == 0)
        {
            fp = NormalizeFingerprint(verifiedPin);
        }

        var name = await HostApi.GetHostnameAsync(address, port);
        if (cancellationToken.IsCancellationRequested)
        {
            // 等明文 /serverinfo 期间用户已取消/关闭对话框：不写 hosts.json、不重建卡片
            PairingLog($"host list 写入已取消（对话框已关闭）：{address}:{port}");
            return;
        }

        if (fp.Length == 0)
        {
            throw new InvalidOperationException("没有可保存的已验证主机指纹。");
        }
        var added = HostStore.AddOrUpdate(_hosts, address, name, port, verifiedPin: fp);
        if (!HostStore.Save(_hosts))
        {
            _hosts = HostStore.Load();
            RebindHostPageAfterHostsReload();
            BuildDeviceCards();
            throw new InvalidOperationException("请检查本地数据目录的写入权限和磁盘空间。");
        }

        BuildDeviceCards();
        PairingLog($"host list {(added ? "+" : "~")} {address}:{port}（{name ?? "未知主机名"}）");

        if (fp.Length > 0)
        {
            PairingLog($"host cert pin {address}:{port} = {fp[..16]}…");
        }
    }

    /// <summary>把指纹规范化为 64 位小写 hex；不合法（空/长度不对/非十六进制）返回空串。</summary>
    private static string NormalizeFingerprint(string? value)
    {
        var fp = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (fp.Length != 64 || !fp.All(Uri.IsHexDigit))
        {
            return string.Empty;
        }

        return fp;
    }

    /// <summary>PEM 证书 → SHA256 指纹（hex 小写）；无效返回空串。</summary>
    private static string CertFingerprint(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            return string.Empty;
        }

        try
        {
            using var cert = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem);
            return Convert.ToHexString(cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
                .ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private async Task<(bool Success, string Message, string? ServerCertPem)> RunPairingAsync(
        string host, string pin, int httpPort = 47989, CancellationToken cancellationToken = default)
    {
        // 共享身份的稳定 uid：已有就原样用；缺 uid/新证书由 CredStore 和 PairAsync 负责成组落盘。
        // 不再在这里删 uid、换 uid 或传空串（取消/失败都不得动共享身份）。
        string uniqueId;
        try
        {
            uniqueId = CredStore.GetOrCreateUid();
        }
        catch (Exception ex)
        {
            PairingLog($"读取本机客户端身份失败：{ex.GetType().Name}: {ex.Message}");
            return (false, "读取本机客户端配对身份失败：" + ex.Message, null);
        }

        Pairing.Result result;
        try
        {
            // 阶段 5 的 HTTPS 对端指纹由 Pairing 内部用 PIN 挑战已验证的服务器证书做逐请求固定
            // （NativeTls.TryGet 的 expectedPin），这里不再设置任何全局"允许未 pin"开关。
            result = await Pairing.PairAsync(
                host,
                pin,
                CredStore.CrtPath,
                CredStore.KeyPath,
                uniqueId,
                httpPort,
                PairingLog,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            PairingLog("配对已被用户取消");
            return (false, "已取消", null);
        }

        // 主机对同一个 uniqueid 只保留一个"等待 PIN"的会话，上一次没完成时再配对会 409。
        // 这里**不换 uid 硬重试**：换了 uid 之后 PIN 也跟着换，用户按界面上看到的 PIN 去主机网页输，
        // 和主机挂着的旧会话对不上，最后变成 403 rejected。
        // 正确做法是如实告诉用户去主机端清理（等超时或重启 Sunshine）。
        if (!result.Success && result.Message.Contains("429", StringComparison.Ordinal))
        {
            PairingLog("主机返回 429（挂起配对请求过多），本次不重试");
            return (false, "主机端挂起的配对请求太多，请等 1–2 分钟（或重启主机上的 Sunshine）再试", null);
        }

        if (!result.Success &&
            (result.Message.Contains("409", StringComparison.Ordinal) ||
             result.Message.Contains("403", StringComparison.Ordinal)))
        {
            PairingLog("主机拒绝了配对请求（409/403），提示用户清理主机端挂起会话");
            return (false, "主机端还有未完成的配对请求（或 PIN 和请求对不上）。请等 1 分钟让主机超时，或重启主机上的 Sunshine 后再试", null);
        }

        // 诊断日志不写明文 PIN（PIN 只在配对对话框里给用户看）
        PairingLog($"result host={host} port={httpPort} success={result.Success} message={result.Message}");
        return (result.Success, result.Message, result.ServerCertPem);
    }

    /// <summary>ML_PAIR=&lt;host&gt; [ML_PAIR_PIN=1234]：不点界面，直接配对，结束后退出（脚本用）。</summary>
    private async Task RunHeadlessPairingAsync(string host)
    {
        var requestedPin = Environment.GetEnvironmentVariable("ML_PAIR_PIN");
        var hasRequestedPin = !string.IsNullOrWhiteSpace(requestedPin) &&
                              requestedPin.Length == 4 && int.TryParse(requestedPin, out _);
        var pin = hasRequestedPin
            ? requestedPin!
            : RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");

        // 诊断日志不写明文 PIN：headless 脚本需要可复现的 PIN 时用 ML_PAIR_PIN 指定，由调用方自己保管。
        PairingLog($"headless start host={host} pinSource={(hasRequestedPin ? "ML_PAIR_PIN" : "random")}（PIN 不写日志）");

        var (success, message, _) = await RunPairingAsync(host, pin);
        PairingLog($"headless done success={success} message={message}");
        await Task.Delay(300);
        DispatcherQueue.TryEnqueue(() => Application.Current.Exit());
    }

    private static void PairingLog(string line)
    {
        DiagLog.Write("pairing.log", line);
    }

    /// <summary>ML_TLS_TEST=&lt;host&gt;：只验客户端证书 + HTTPS，结束退出。</summary>
    private async Task RunTlsProbeAsync(string host)
    {
        // 用共享身份的稳定 uid（自带缺失兜底，不再直接读文件导致缺文件异常）
        string uniqueId;
        try
        {
            uniqueId = CredStore.GetOrCreateUid();
        }
        catch (Exception ex)
        {
            PairingLog("tls probe: 读取本机客户端身份失败 " + ex.Message);
            await Task.Delay(200);
            DispatcherQueue.TryEnqueue(() => Application.Current.Exit());
            return;
        }

        var result = await Pairing.ProbeTlsAsync(
            host,
            CredStore.CrtPath,
            CredStore.KeyPath,
            uniqueId);
        PairingLog("tls probe: " + result);
        await Task.Delay(200);
        DispatcherQueue.TryEnqueue(() => Application.Current.Exit());
    }

    // ---------------- 材质 ----------------

    private void BackdropBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady) { return; }   // 加载期间的 SelectedIndex 赋值不要触发材质切换
        if (BackdropBox.SelectedIndex >= 0)
        {
            ApplyBackdrop(BackdropBox.SelectedIndex);
        }
    }

    private void AppRowsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || RootGrid is null) { return; }

        _cardRowsRetries = 0;
        var rows = AppRowsBox.SelectedIndex == 0 ? 1 : 2;
        if (_settings.AppCardRows != rows)
        {
            _settings.AppCardRows = rows;
            PersistSettings(rows == 1 ? "应用卡片行数：单行" : "应用卡片行数：双行");
        }

        ApplyAppCardRows();
    }

    private void ApplyBackdrop(int index)
    {
        // XAML 解析期间 SelectedIndex 会先触发一次 SelectionChanged，此时控件还没就绪
        if (RootGrid is null)
        {
            return;
        }

        if (_settingsReady && _settings.BackdropKind != index)
        {
            _settings.BackdropKind = index;
            PersistSettings("窗口材质：" + index);
        }

        switch (index)
        {
            case 0:
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                RootGrid.Background = null;
                break;
            case 1:
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                RootGrid.Background = null;
                break;
            case 2:
                SystemBackdrop = new DesktopAcrylicBackdrop();
                RootGrid.Background = null;
                break;
            default:
                SystemBackdrop = null;
                RootGrid.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"];
                break;
        }
    }

    // ---------------- 导航 ----------------

    /// <summary>切页时的过渡：淡入 + 从下方 16px 上滑（Composition，无布局开销）。</summary>
    /// <summary>
    /// 进页：复刻 Windows 官方「页面刷新」过渡（上滑 30px + 淡入，250ms，
    /// cubic-bezier(0.1,0.9,0.2,1)）。先等一帧让布局完成再启动动画，避免首帧卡顿。
    /// </summary>
    private void AnimatePageIn(FrameworkElement page)
    {
        if (page is null)
        {
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(page);
            var compositor = visual.Compositor;

            ElementCompositionPreview.SetIsTranslationEnabled(page, true);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Opacity = 0.5f;
            visual.Properties.InsertVector3("Translation", new Vector3(0f, 30f, 0f));

            // 布局完成后再启动动画：元素刚变 Visible 时立即动画会掉帧
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    var easing = compositor.CreateCubicBezierEasingFunction(
                        new Vector2(0.1f, 0.9f),
                        new Vector2(0.2f, 1f));

                    var slide = compositor.CreateVector3KeyFrameAnimation();
                    slide.InsertKeyFrame(1f, Vector3.Zero, easing);
                    slide.Duration = TimeSpan.FromMilliseconds(250);

                    var fade = compositor.CreateScalarKeyFrameAnimation();
                    fade.InsertKeyFrame(1f, 1f, easing);
                    fade.Duration = TimeSpan.FromMilliseconds(250);

                    visual.StartAnimation("Translation", slide);
                    visual.StartAnimation("Opacity", fade);
                }
                catch (Exception ex)
                {
                    visual.Opacity = 1f;
                    LogDiag($"AnimatePageIn(start) failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            LogDiag($"AnimatePageIn failed: {ex.Message}");
        }

        // 兜底：动画若被中途打断，Translation/Opacity 会留在半路，
        // 页面看起来像被拽偏 / 滚动时"弹回"。等动画时长过去后强制归位。
        _ = ResetPageVisualAsync(page);
    }

    private async Task ResetPageVisualAsync(FrameworkElement page)
    {
        try
        {
            await Task.Delay(400);
            if (!ReferenceEquals(page, _activePage))
            {
                return;
            }

            var visual = ElementCompositionPreview.GetElementVisual(page);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch
        {
        }
    }

    /// <summary>窗口激活时把当前页透明度归位（防止动画被打断后页面透明）。</summary>
    private void NormalizeActivePageOpacity()
    {
        try
        {
            // 开屏遮罩如果因为动画被中断没来得及收起，会整窗盖住所有内容。
            // 但启动前 1 秒内不要动它，否则会把正在播放的开屏动画直接掐掉。
            if (_splashShownMs > 0 &&
                Environment.TickCount64 - _splashShownMs > 1200 &&
                SplashOverlay.Visibility == Visibility.Visible)
            {
                SplashOverlay.Visibility = Visibility.Collapsed;
                LogDiag("splash overlay force-collapsed");
            }

            if (_activePage is { } page && page.Visibility == Visibility.Visible)
            {
                var visual = ElementCompositionPreview.GetElementVisual(page);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                LogDiag($"NormalizeActivePageOpacity: {page.Name} opacity=1 " +
                        $"root={RootGrid.ActualWidth:F0}x{RootGrid.ActualHeight:F0} " +
                        $"nav.vis={Nav.Visibility} splash.vis={SplashOverlay.Visibility} " +
                        $"devices={DeviceList.Items.Count}");
            }
        }
        catch (Exception ex)
        {
            LogDiag($"NormalizeActivePageOpacity failed: {ex.Message}");
        }
    }

    /// <summary>出页：下滑位移后隐藏（不做透明度动画，避免和进页互相打架）。</summary>
    private void AnimatePageOut(FrameworkElement page)
    {
        if (page is null || page.Visibility != Visibility.Visible)
        {
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(page);
            var compositor = visual.Compositor;

            ElementCompositionPreview.SetIsTranslationEnabled(page, true);
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(1f, new Vector3(0f, -12f, 0f));
            slide.Duration = TimeSpan.FromMilliseconds(120);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Translation", slide);
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (ReferenceEquals(page, _activePage) || page.Visibility != Visibility.Visible)
                {
                    return;
                }

                page.Visibility = Visibility.Collapsed;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
            };
        }
        catch (Exception ex)
        {
            LogDiag($"AnimatePageOut failed: {ex.Message}");
        }
    }

    /// <summary>切页：旧页淡出、新页淡入上滑。</summary>
    /// <summary>诊断日志：写到 %LOCALAPPDATA%\MoonlightForPC\app.log（安装目录可能不可写）。</summary>
    private static void LogDiag(string message)
    {
        if (!LoggingEnabled)
        {
            return;
        }

        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}";

        // 依次尝试：%LOCALAPPDATA%\MoonlightForPC → exe 目录 → %TEMP%
        // （非打包 WinUI 应用里 GetFolderPath(LocalApplicationData) 偶发返回空串，
        //  这时 Path.Combine 会算出相对路径，写盘静默失败）
        var candidates = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(System.IO.Path.Combine(localAppData, "MoonlightForPC"));
        }
        candidates.Add(AppContext.BaseDirectory);
        candidates.Add(System.IO.Path.GetTempPath());

        foreach (var dir in candidates)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "app.log"), line);
                return;
            }
            catch
            {
                // 换下一个候选目录
            }
        }
    }

    /// <summary>设置页开关控制的日志总开关（主窗口与串流窗口共享）。</summary>
    internal static bool LoggingEnabled { get; set; } = true;

    // ---------------- 设置页自绘滚动：单一 Rendering + 临界阻尼弹簧 ----------------
    // 旧实现每次滚轮/触屏惯性都新建 Storyboard 去写 TranslateTransform.Y 与 ScrollBar.Value：
    // 多个动画同时存活会互相抢属性，Completed 又把旧终点写回，反向/连续滚动时就会回跳。
    // 现在只有唯一驱动 CompositionTarget.Rendering（按需挂、收敛即卸）：
    //   _settingsOffset 当前实际偏移，_settingsVelocity 真实速度（DIP/s），_settingsTarget 目标偏移。
    //   每帧按真实 dt 做临界阻尼（ζ=1，ω=30/s）解析积分（纯函数见 SettingsScrollMath.AdvanceSpring）：
    //   滚轮只改目标；同向连续滚在目标上累加并保留速度，反向/首次从当前偏移起算并清旧速度；
    //   松手后不另设定时器/额外位移，靠现有速度自然滑行减速。
    // 每帧把偏移写给内容平移和滚动条，程序写滚动条时屏蔽 ValueChanged 防回灌；
    // 停稳、撞边、拖动、尺寸变化、隐藏/关闭都会清速度。
    private double _settingsTarget;
    private double _settingsOffset;
    private double _settingsVelocity;          // 真实速度（DIP/s，向下为正），临界阻尼弹簧的状态
    private int _settingsWheelDirection;       // 上次滚轮方向：-1 偏移减小（向上）/ +1 偏移增大（向下）/ 0 无
    private bool _settingsRenderHooked;
    private long _settingsLastRenderQpc;
    private int _settingsRenderFrames;
    private int _settingsBarEchoIgnored;
    private double _settingsPeakVelocity;      // 本轮峰值速度（DIP/s），诊断用
    private double _settingsPeakAcceleration;  // 本轮峰值加速度（DIP/s²），诊断用
    private bool _settingsSyncingScrollBar;     // 程序正在写 ScrollBar.Value，忽略随之而来的 ValueChanged
    private bool _refreshingSettingsRange;
    private double _lastSettingsPageHeight;
    private bool _mainWindowClosed;

    private void InitSettingsSmoothScroll()
    {
        // 三列布局下滚动视口只是 SettingsHost 的第一列：视口自身尺寸变化（列宽/列高变化）也要重算裁剪与范围。
        // SettingsHost 的 SizeChanged 继续保留；两者都进 RefreshSettingsScrollRange，内部有防重入与落位逻辑。
        SettingsViewport.SizeChanged += (_, _) =>
        {
            if (SettingsHost.Visibility == Visibility.Visible)
            {
                RefreshSettingsScrollRange();
            }
        };

        // 不再创建 DispatcherTimer / Storyboard：渲染钩子由滚轮或触屏惯性按需挂上，见 EnsureSettingsScrollRendering。
        LogScrollDiag($"scroll init: source=init mode=critically-damped omegaPerSec={SettingsScrollMath.OmegaPerSec:F0} " +
                      $"wheelStepDip={SettingsScrollMath.WheelStepDip:F0} snapEpsDip={SettingsScrollMath.SnapEpsilonDip:F2} " +
                      $"snapVelPerSec={SettingsScrollMath.SnapVelocityPerSec:F1}");
    }

    private double SettingsScrollMax()
    {
        var viewport = SettingsViewport.ActualHeight;
        var content = SettingsPage.ActualHeight;
        if (double.IsNaN(viewport) || double.IsNaN(content) || viewport <= 0 || content <= viewport)
        {
            return 0;   // 内容本身不需要滚动：没有可滚范围（也不向导航取末组偏移）
        }

        // 自然最大值只由已测好的内容/视口高度得到；分类跳转需要末组标题也能靠顶时，
        // 由导航按缓存的分类位置给出更大的上限（SettingsLastSectionOffset）。
        // 本方法每帧都会被调用：这里绝不 Measure/UpdateLayout，SettingsLastSectionOffset() 只读缓存。
        return Math.Max(content - viewport, SettingsLastSectionOffset());
    }

    private void SettingsHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 最小化/隐藏时宿主会先变成 0 尺寸：不能用 max=0 把目标和位置清零，等恢复出尺寸再刷新。
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
        {
            return;
        }

        RefreshSettingsScrollRange();
    }

    /// <summary>内容高度变化（展开提示、换主机等）时刷新可滚范围。</summary>
    private void SettingsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SettingsHost.Visibility != Visibility.Visible)
        {
            return;
        }

        // 高度没变就别刷（否则会和自己改滚动条/裁剪形成循环）
        if (Math.Abs(SettingsPage.ActualHeight - _lastSettingsPageHeight) < 1.0)
        {
            return;
        }

        _lastSettingsPageHeight = SettingsPage.ActualHeight;
        RefreshSettingsScrollRange();
    }

    /// <summary>重算可滚范围/滚动条/裁剪。设置页是先 Collapsed 后显示的，首次 SizeChanged
    /// 时内容还没测量出来，必须另找时机刷新，否则 Maximum 一直是 0（滚一次就再也滚不动）。</summary>
    private void RefreshSettingsScrollRange()
    {
        // 防重入：本方法会改 ScrollBar.Maximum/Visibility/Value，可能再次触发 SizeChanged/ValueChanged
        if (_refreshingSettingsRange)
        {
            return;
        }

        // 尚未布局/最小化隐藏时视口尺寸为 0：此时 max=0 是假象，不能用它清掉目标与显示位置。
        // 三列布局下裁剪只按第一列 SettingsViewport 的实际尺寸，不再用整页 SettingsHost 的宽高。
        var viewportWidth = SettingsViewport.ActualWidth;
        var viewportHeight = SettingsViewport.ActualHeight;
        if (double.IsNaN(viewportWidth) || double.IsNaN(viewportHeight) || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        _refreshingSettingsRange = true;
        try
        {
            SettingsViewport.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, viewportWidth, viewportHeight),
            };

            // 先让导航按当前布局刷新分类位置缓存（首帧也要先做），再取 max：
            // SettingsScrollMax → SettingsLastSectionOffset() 只读这份缓存，不能拿到上一轮的旧位置。
            // 此时 _refreshingSettingsRange 为 true：导航侧对滚动条/尺寸的操作不会被误当用户拖动。
            RefreshSettingsNavigation();

            var max = Math.Max(0, SettingsScrollMax());
            SettingsScrollBar.Maximum = max;
            SettingsScrollBar.ViewportSize = Math.Max(1, viewportHeight);
            SettingsScrollBar.Visibility = max > 0.5 ? Visibility.Visible : Visibility.Collapsed;

            // 尺寸变化/重新显示：停掉每帧追踪，把目标夹进新范围并直接落位（不在这里继续动画，
            // 否则窗口拖动缩放时 SizeChanged 每帧都来，会形成尺寸→滚动→尺寸的反馈）。
            var wasAnimating = _settingsRenderHooked;
            StopSettingsScrollRendering();
            _settingsWheelDirection = 0;

            var targetBefore = _settingsTarget;
            var offsetBefore = _settingsOffset;
            var velocityBefore = _settingsVelocity;
            _settingsVelocity = 0;   // 尺寸变化：停稳落位并清速度，不把旧动量带进新范围
            _settingsTarget = Math.Clamp(_settingsTarget, 0, max);
            _settingsOffset = _settingsTarget;
            ApplySettingsScrollFrame(_settingsOffset, syncBar: true);
            UpdateSettingsNavigation(_settingsOffset);

            LogScrollDiag($"scroll range: source=range host={SettingsHost.ActualWidth:F0}x{SettingsHost.ActualHeight:F0} " +
                          $"viewport={viewportWidth:F0}x{viewportHeight:F0} " +
                          $"page={SettingsPage.ActualWidth:F0}x{SettingsPage.ActualHeight:F0} max={max:F0} " +
                          $"barVis={SettingsScrollBar.Visibility} offset={offsetBefore:F1}->{_settingsOffset:F1} " +
                          $"target={targetBefore:F1}->{_settingsTarget:F1} vel={velocityBefore:F1}->0 animating={wasAnimating}");
        }
        finally
        {
            _refreshingSettingsRange = false;
        }

        // 落位完成（bar 的 Maximum/Value 已是新范围）后再最终通知一次导航；幂等，只刷新高亮/缓存，不写滚动状态。
        RefreshSettingsNavigation();
    }

    /// <summary>
    /// 分类栏跳转：清掉旧速度、滚轮方向与触屏状态，把目标指向该分类标题对应的绝对偏移（DIP，已按当前范围钳位），
    /// 再交给同一个 CompositionTarget.Rendering 临界阻尼驱动逐帧滚过去（不另起动画、不瞬移）。
    /// 每帧写滚动条仍走 ApplySettingsScrollFrame 的回声抑制，不会回灌成新的滚动目标；
    /// 目标与当前位置重合时直接落位并停掉驱动。分类栏只调用本方法，不直接改偏移/滚动条。
    /// </summary>
    private void JumpToSettingsSection(double offset)
    {
        if (_mainWindowClosed)
        {
            return;
        }

        var offsetBefore = _settingsOffset;
        var targetBefore = _settingsTarget;
        var velocityBefore = _settingsVelocity;
        var directionBefore = _settingsWheelDirection;
        var wasTouchActive = _settingsTouchActive;

        // 清触屏状态：还在拖动/捕获时先松开捕获，避免随后的 PointerMoved 把位置又拉回手指处。
        if (_settingsTouchActive || _settingsTouchPointerId != 0)
        {
            try { SettingsViewport.ReleasePointerCaptures(); } catch { }
        }
        ResetSettingsTouch();

        if (SettingsHost.Visibility != Visibility.Visible || SettingsViewport.ActualHeight <= 0)
        {
            return;   // 页面不可见/最小化：不启动后台驱动；重新显示时由范围刷新落位
        }

        var max = Math.Max(0, SettingsScrollMax());
        var target = Math.Clamp(offset, 0, max);
        var wasAnimating = _settingsRenderHooked;

        // 跳转是一轮全新的追踪：清旧速度与滚轮方向，不从旧运动带惯性。
        _settingsVelocity = 0;
        _settingsWheelDirection = 0;
        _settingsTarget = target;

        if (Math.Abs(_settingsTarget - _settingsOffset) <= SettingsScrollMath.SnapEpsilonDip)
        {
            // 已经在分类标题位置：直接落位（滚动条同步仍防回灌），停掉每帧驱动。
            _settingsOffset = target;
            _settingsTarget = target;
            ApplySettingsScrollFrame(_settingsOffset, syncBar: true);
            UpdateSettingsNavigation(_settingsOffset);
            StopSettingsScroll("jump-reached");
            _settingsVelocity = 0;
            LogScrollDiag($"scroll jump: source=jump requested={offset:F1} target={target:F1} max={max:F1} " +
                          $"offset={offsetBefore:F1}->{_settingsOffset:F1} targetBefore={targetBefore:F1} " +
                          $"vel={velocityBefore:F1}->0 dir={directionBefore}->0 touch={wasTouchActive}->False " +
                          $"wasAnimating={wasAnimating} settled=true hooked={_settingsRenderHooked}");
            return;
        }

        var starting = !_settingsRenderHooked;
        EnsureSettingsScrollRendering();
        LogScrollDiag($"scroll jump: source=jump requested={offset:F1} target={target:F1} max={max:F1} " +
                      $"offset={offsetBefore:F1} targetBefore={targetBefore:F1} vel={velocityBefore:F1}->0 " +
                      $"dir={directionBefore}->0 touch={wasTouchActive}->False " +
                      $"wasAnimating={wasAnimating} hooked={_settingsRenderHooked} starting={starting}");
        if (starting)
        {
            LogScrollDiag($"scroll frame start: source=jump offset={_settingsOffset:F1} target={_settingsTarget:F1} " +
                          $"vel={_settingsVelocity:F1} max={max:F1} omega={SettingsScrollMath.OmegaPerSec:F0}");
        }
    }

    // ---------------- 设置页触屏/触控笔拖动 ----------------
    // 自绘滚动没有 ScrollViewer，触屏拖动自己补（原逻辑不变）：
    // 拖动直接跟手（立即写 offset/target，不经过追踪器）；松手按速度给一个目标滑行距离（glide），
    // 由同一个 Rendering 临界阻尼追踪器从速度 0 滑完（不再有第二套惯性动画）。

    private bool _settingsTouchActive;
    private bool _settingsTouchMoved;
    private uint _settingsTouchPointerId;
    private double _settingsTouchStartY;
    private double _settingsTouchStartOffset;
    private double _settingsTouchVelocity;   // px/ms，负值 = 手指往下（内容上移）。松手时用它算惯性
    private double _settingsTouchLastY;
    private long _settingsTouchLastTick;

    private void SettingsViewport_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var type = e.Pointer.PointerDeviceType;
        if (type is not (Microsoft.UI.Input.PointerDeviceType.Touch or Microsoft.UI.Input.PointerDeviceType.Pen))
        {
            return;   // 鼠标交给滚轮/滚动条，不抢按下
        }

        // 按住即接管：正在跑的滚轮/上次惯性先停下，从当前实际偏移起跟手（清掉未走完的行程）。
        StopSettingsScroll("touch-down");
        _settingsWheelDirection = 0;
        _settingsTarget = _settingsOffset;

        _settingsTouchActive = true;
        _settingsTouchMoved = false;
        _settingsTouchPointerId = e.Pointer.PointerId;
        _settingsTouchStartY = e.GetCurrentPoint(SettingsViewport).Position.Y;
        _settingsTouchStartOffset = _settingsOffset;   // 以当前实际显示位置为准
        _settingsTouchLastY = _settingsTouchStartY;
        _settingsTouchLastTick = Environment.TickCount64;
        _settingsTouchVelocity = 0;
        SettingsViewport.CapturePointer(e.Pointer);
        LogScrollDiag($"scroll touch down: source=touch id={_settingsTouchPointerId} y={_settingsTouchStartY:F1} " +
                      $"offset={_settingsOffset:F1} target={_settingsTarget:F1} max={SettingsScrollMax():F1}");
    }

    private void SettingsViewport_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_settingsTouchActive || e.Pointer.PointerId != _settingsTouchPointerId)
        {
            return;
        }

        var y = e.GetCurrentPoint(SettingsViewport).Position.Y;
        var dy = y - _settingsTouchStartY;
        if (!_settingsTouchMoved && Math.Abs(dy) < 8)
        {
            return;   // 阈值内当点按，避免把下拉/滑块的轻触当成拖动
        }

        var max = SettingsScrollMax();
        if (max <= 0)
        {
            return;
        }

        // 采样拖动速度（指数平滑）：拖得越快，松手后惯性滑得越远
        var now = Environment.TickCount64;
        var dt = Math.Max(8.0, now - _settingsTouchLastTick);
        var v = (y - _settingsTouchLastY) / dt;   // px/ms
        _settingsTouchVelocity = _settingsTouchVelocity * 0.6 + v * 0.4;
        _settingsTouchLastY = y;
        _settingsTouchLastTick = now;

        _settingsTouchMoved = true;
        var offset = Math.Clamp(_settingsTouchStartOffset - dy, 0, max);
        _settingsOffset = offset;
        _settingsTarget = offset;
        ApplySettingsScrollFrame(offset, syncBar: true);   // 跟手：不经过追踪器，立即落位
        UpdateSettingsNavigation(offset);                  // 触屏跟手同样刷新分类指示
        e.Handled = true;
    }

    private void SettingsViewport_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _settingsTouchPointerId)
        {
            return;
        }

        var moved = _settingsTouchMoved;
        var velocity = _settingsTouchVelocity;
        ResetSettingsTouch();
        SettingsViewport.ReleasePointerCapture(e.Pointer);

        if (!moved)
        {
            return;
        }

        e.Handled = true;

        // 惯性：松手后按速度给一个目标滑行距离，由同一个 Rendering 临界阻尼追踪器（速度 0 起滑）滑完。
        // 慢慢松手就留在原地（没有速度 → 不挂追踪器，惯性不会复活）。
        var max = Math.Max(0, SettingsScrollMax());
        if (Math.Abs(velocity) < 0.02 || max <= 0)
        {
            LogScrollDiag($"scroll touch up: source=touch moved={moved} velocity={velocity:F3} " +
                          $"offset={_settingsOffset:F1} target={_settingsTarget:F1} glide=0 max={max:F1} hooked={_settingsRenderHooked}");
            return;
        }

        var glide = Math.Clamp(-velocity * 300.0, -600.0, 600.0);
        var target = Math.Clamp(_settingsOffset + glide, 0, max);
        _settingsTarget = target;
        var starting = !_settingsRenderHooked;
        EnsureSettingsScrollRendering();
        LogScrollDiag($"scroll touch up: source=touch moved={moved} velocity={velocity:F3} " +
                      $"offset={_settingsOffset:F1} glide={glide:F1} target={target:F1} max={max:F1} " +
                      $"hooked={_settingsRenderHooked} starting={starting}");
    }

    private void SettingsViewport_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        ResetSettingsTouch();
    }

    private void ResetSettingsTouch()
    {
        _settingsTouchActive = false;
        _settingsTouchMoved = false;
        _settingsTouchPointerId = 0;
        _settingsTouchVelocity = 0;
    }

    /// <summary>
    /// 设置页滚轮：一格 90 DIP（高精度按 delta 比例）只改目标，由唯一的 Rendering 临界阻尼追踪器平滑过去。
    /// 同向连续滚动在目标上累加并保留现有速度（连续滚同向不丢动量）；反向或停稳后的首次以当前实际偏移为基准、
    /// 并清掉旧速度。不附加延迟惯性：松手后由弹簧带着现有速度自然滑行减速。速度/加速度写入日志供诊断。
    /// </summary>
    private void SettingsPage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var wheel = e.GetCurrentPoint(SettingsHost).Properties;
        if (wheel.IsHorizontalMouseWheel || wheel.MouseWheelDelta == 0)
        {
            return;   // 只处理垂直滚轮；水平滚轮（部分高精度触控板会发）忽略，不当作垂直滚动
        }

        var delta = wheel.MouseWheelDelta;
        e.Handled = true;

        var max = Math.Max(0, SettingsScrollMax());
        var offsetBefore = _settingsOffset;
        var targetBefore = _settingsTarget;
        var velocityBefore = _settingsVelocity;

        // 纯函数结算：同向在目标上累加并保留速度 / 反向或首次从当前实际偏移起算并清速度 / 钳位 [0, max]。
        var plan = SettingsScrollMath.ComputeWheelTarget(offsetBefore, targetBefore, delta, max, _settingsWheelDirection);
        _settingsWheelDirection = plan.Direction;

        if (max <= 0)
        {
            LogScrollDiag($"scroll wheel: source=wheel delta={delta} max={max:F1} offset={offsetBefore:F1} " +
                          $"target={targetBefore:F1} dir={plan.Direction} reversed={plan.Reversed} " +
                          $"keepVel={plan.KeepVelocity} vel={velocityBefore:F1} skipped=no-range");
            return;
        }

        if (!plan.KeepVelocity)
        {
            _settingsVelocity = 0;   // 反向/新一轮：清旧速度，从当前实际位置重新加速（不先向旧方向冲）
        }

        _settingsTarget = plan.Target;
        var accel = SettingsScrollMath.Acceleration(offsetBefore, _settingsVelocity, _settingsTarget);

        LogScrollDiag($"scroll wheel: source=wheel delta={delta} max={max:F1} offset={offsetBefore:F1} " +
                      $"target={targetBefore:F1}->{_settingsTarget:F1} dir={plan.Direction} reversed={plan.Reversed} " +
                      $"keepVel={plan.KeepVelocity} vel={velocityBefore:F1}->{_settingsVelocity:F1} accel={accel:F1} " +
                      $"animating={_settingsRenderHooked} host={SettingsHost.ActualHeight:F0} page={SettingsPage.ActualHeight:F0}");

        if (Math.Abs(_settingsTarget - _settingsOffset) <= SettingsScrollMath.SnapEpsilonDip &&
            Math.Abs(_settingsVelocity) <= SettingsScrollMath.SnapVelocityPerSec)
        {
            // 贴边/目标与当前位置重合且没有残余速度：落位，不挂追踪器空转。
            _settingsOffset = _settingsTarget;
            _settingsVelocity = 0;
            ApplySettingsScrollFrame(_settingsOffset, syncBar: true);
            UpdateSettingsNavigation(_settingsOffset);   // 滚轮贴边直接落位：同步分类指示
            StopSettingsScroll("target-reached");
            _settingsWheelDirection = 0;
            return;
        }

        // 已有钩子就复用（绝不重复挂）；只有首次或上一轮已收敛时才真正新挂。
        var starting = !_settingsRenderHooked;
        EnsureSettingsScrollRendering();
        if (starting)
        {
            LogScrollDiag($"scroll frame start: source=wheel offset={_settingsOffset:F1} target={_settingsTarget:F1} " +
                          $"vel={_settingsVelocity:F1} accel={accel:F1} max={max:F1} reversed={plan.Reversed} " +
                          $"omega={SettingsScrollMath.OmegaPerSec:F0}");
        }
    }

    /// <summary>按需挂上唯一的每帧回调；已经在跑就复用，不允许出现第二路驱动。</summary>
    private void EnsureSettingsScrollRendering()
    {
        if (_settingsRenderHooked || _mainWindowClosed)
        {
            return;
        }

        _settingsRenderHooked = true;
        _settingsLastRenderQpc = System.Diagnostics.Stopwatch.GetTimestamp();   // 首帧 dt 从挂钩时刻算起
        _settingsRenderFrames = 0;
        _settingsBarEchoIgnored = 0;
        _settingsPeakVelocity = Math.Abs(_settingsVelocity);
        _settingsPeakAcceleration = 0;
        CompositionTarget.Rendering += SettingsScroll_RenderFrame;
    }

    /// <summary>只卸载每帧回调（不改 offset/target）。</summary>
    private void StopSettingsScrollRendering()
    {
        if (!_settingsRenderHooked)
        {
            return;
        }

        _settingsRenderHooked = false;
        CompositionTarget.Rendering -= SettingsScroll_RenderFrame;
    }

    /// <summary>带原因地停止每帧驱动，并留下关键状态（offset/target/速度/峰值速度与加速度/帧数/被挡下的滚动条回声数）。</summary>
    private void StopSettingsScroll(string reason)
    {
        if (!_settingsRenderHooked)
        {
            return;
        }

        StopSettingsScrollRendering();
        LogScrollDiag($"scroll frame stop: source=frame reason={reason} frames={_settingsRenderFrames} " +
                      $"offset={_settingsOffset:F2} target={_settingsTarget:F2} vel={_settingsVelocity:F1} " +
                      $"peakVel={_settingsPeakVelocity:F1} peakAccel={_settingsPeakAcceleration:F0} " +
                      $"barEchoIgnored={_settingsBarEchoIgnored}");
        _settingsVelocity = 0;   // 停住的原因不论（拖动/隐藏/关窗/到边），都不把旧速度留到下一轮
    }

    /// <summary>
    /// 唯一驱动：CompositionTarget.Rendering 每帧按真实 dt 做临界阻尼解析积分（SettingsScrollMath.AdvanceSpring）。
    /// 滚轮反向时目标已重定到“当前偏移 ± 步长”且旧速度清零；同向时目标累加、速度保留，松手后由弹簧自然减速。
    /// 撞边钳位并清速度、停稳吸附与清零速度都在纯函数与本方法内完成。
    /// </summary>
    private void SettingsScroll_RenderFrame(object? sender, object e)
    {
        if (!_settingsRenderHooked)
        {
            return;
        }

        // 页面隐藏/窗口关闭/最小化到 0 尺寸：立刻卸载回调，避免后台空转或把目标误钳成 0；
        // 重新显示/恢复后由 SwitchPage 或 SettingsHost_SizeChanged → RefreshSettingsScrollRange 落位。
        if (_mainWindowClosed || SettingsHost.Visibility != Visibility.Visible || SettingsHost.ActualHeight <= 0)
        {
            var reason = _mainWindowClosed ? "closed" : (SettingsHost.Visibility != Visibility.Visible ? "hidden" : "minimized");
            StopSettingsScroll(reason);
            return;
        }

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var elapsedTicks = now - _settingsLastRenderQpc;
        _settingsLastRenderQpc = now;
        var dtSec = elapsedTicks > 0 ? (double)elapsedTicks / System.Diagnostics.Stopwatch.Frequency : 0.0;

        var max = Math.Max(0, SettingsScrollMax());
        var target = Math.Clamp(_settingsTarget, 0, max);
        _settingsTarget = target;

        // 加速度诊断：积分前瞬时 a = ω²(target - x) - 2ωv（DIP/s²）；峰值随 settle/stop 日志输出，不逐帧打日志。
        var accel = SettingsScrollMath.Acceleration(_settingsOffset, _settingsVelocity, target);
        _settingsPeakAcceleration = Math.Max(_settingsPeakAcceleration, Math.Abs(accel));
        _settingsPeakVelocity = Math.Max(_settingsPeakVelocity, Math.Abs(_settingsVelocity));

        var step = SettingsScrollMath.AdvanceSpring(_settingsOffset, _settingsVelocity, target, max, dtSec);
        _settingsRenderFrames++;
        _settingsOffset = step.Offset;
        _settingsVelocity = step.VelocityPerSec;
        _settingsPeakVelocity = Math.Max(_settingsPeakVelocity, Math.Abs(_settingsVelocity));
        ApplySettingsScrollFrame(_settingsOffset, syncBar: true);
        UpdateSettingsNavigation(_settingsOffset);   // 每帧（含收敛帧）：分类指示跟着实际偏移走

        if (step.Settled)
        {
            // Settled 时纯函数已返回 (target, 0)；这里再清零一次方向，下一次滚轮从静止开始。
            LogScrollDiag($"scroll settle: source=frame frames={_settingsRenderFrames} dtMs={dtSec * 1000.0:F2} " +
                          $"offset={_settingsOffset:F2} target={target:F2} max={max:F1} vel={_settingsVelocity:F1} " +
                          $"peakVel={_settingsPeakVelocity:F1} peakAccel={_settingsPeakAcceleration:F0} " +
                          $"barEchoIgnored={_settingsBarEchoIgnored}");
            StopSettingsScrollRendering();
            _settingsVelocity = 0;
            _settingsWheelDirection = 0;
        }
    }

    /// <summary>
    /// 用户拖动滚动条：直接跟手，停掉正在跑的追踪。程序自己同步滚动条（每帧/触屏跟手/范围刷新）
    /// 触发的 ValueChanged 由 _settingsSyncingScrollBar 挡下，绝不回写成新的滚动目标。
    /// </summary>
    private void SettingsScrollBar_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingsSyncingScrollBar)
        {
            _settingsBarEchoIgnored++;   // 程序同步滚动条的回声：只计数，不回灌
            return;
        }

        if (_refreshingSettingsRange)
        {
            return;   // 范围刷新过程中控件对值的钳制/初始化，不是用户拖动
        }

        if (Math.Abs(e.NewValue - _settingsOffset) < 0.01)
        {
            _settingsBarEchoIgnored++;   // 值就是程序刚写过去的当前偏移：迟到的回声，仍不回灌
            return;
        }

        var max = Math.Max(0, SettingsScrollMax());
        var value = Math.Clamp(e.NewValue, 0, max);
        if (Math.Abs(value - _settingsOffset) < 0.01 && Math.Abs(value - _settingsTarget) < 0.01)
        {
            return;   // 值没实质变化：不打断追踪，也不刷日志
        }

        StopSettingsScroll("bar-drag");
        _settingsWheelDirection = 0;
        _settingsOffset = value;
        _settingsTarget = value;
        SettingsTranslate.Y = -value;
        UpdateSettingsNavigation(value);   // 用户拖动滚动条：分类指示立即跟随
        LogScrollDiag($"scroll bar: source=bar value={e.NewValue:F1} offset={value:F1} max={max:F1}");
    }

    /// <summary>把当前偏移写到内容平移与滚动条；写滚动条期间置同步标志，阻止 ValueChanged 回灌成输入。</summary>
    private void ApplySettingsScrollFrame(double offset, bool syncBar)
    {
        SettingsTranslate.Y = -offset;
        if (!syncBar)
        {
            return;
        }

        var barValue = Math.Clamp(offset, 0, Math.Max(0, SettingsScrollBar.Maximum));
        if (Math.Abs(SettingsScrollBar.Value - barValue) < 0.0001)
        {
            return;
        }

        _settingsSyncingScrollBar = true;
        try
        {
            SettingsScrollBar.Value = barValue;
        }
        catch
        {
            // 关闭/卸载过程中控件可能已不可用，忽略
        }
        finally
        {
            _settingsSyncingScrollBar = false;
        }
    }

    private void SwitchPage(FrameworkElement? outgoing, FrameworkElement incoming)
    {
        // 出页立即隐藏：两页不会重叠；入场动画交给 XAML 的 EntranceThemeTransition
        if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
        {
            outgoing.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(outgoing, SettingsHost))
            {
                StopSettingsScroll("page-hidden");   // 离开设置页：卸载渲染回调，不留后台空转
            }
        }

        _activePage = incoming;
        LogDiag($"SwitchPage: incoming={incoming.Name} computers.vis={ComputersPage.Visibility} " +
                $"settings.vis={SettingsHost.Visibility} about.vis={AboutHost.Visibility}");
        // 刷新按钮只在「电脑」页显示（它挂在内容容器上，位置贴右上角）
        RefreshHostsPanel.Visibility = ReferenceEquals(incoming, ComputersPage) ? Visibility.Visible : Visibility.Collapsed;
        incoming.Visibility = Visibility.Visible;
        AnimatePageIn(incoming);

        if (!ReferenceEquals(incoming, ComputersPage))
        {
            CancelLanDiscovery();   // 离页即停，不让隐藏页面收到迟到的发现结果。
        }
        else if (!ReferenceEquals(outgoing, ComputersPage))
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => StartLanDiscovery());
        }

        // 设置页是延后测量的：等布局跑完一帧再刷新滚动范围
        if (ReferenceEquals(incoming, SettingsHost))
        {
            DispatcherQueue.TryEnqueue(RefreshSettingsScrollRange);
        }
    }
    /// <summary>串流中关闭主窗口：提示会退出串流。</summary>
    private async void MainWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_streamWindow is null || _closeConfirmed)
        {
            return;
        }

        args.Cancel = true;

        try
        {
            var dialog = new ContentDialog
            {
                Title = "关闭窗口会退出串流",
                Content = new TextBlock
                {
                    Text = "当前正在串流。关闭主窗口会同时结束串流并退出应用。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "关闭窗口并退出",
                CloseButtonText = "继续串流",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot,
            };

            if (await dialog.ShowLocalizedAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }
        catch
        {
            return;
        }

        _closeConfirmed = true;

        try { _streamWindow?.Close(); } catch { }

        // 再次触发 Closing，这会儿直接放行
        DispatcherQueue.TryEnqueue(() => Close());
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = args.IsSettingsSelected
            ? "settings"
            : (args.SelectedItem as NavigationViewItem)?.Tag as string;

        if (tag is not null && tag != "pair")
        {
            // NavigationView 有时会重复触发同一个选中项（重新激活/重载时），
            // 那时不能把主机详情页关掉
            if (tag == _lastNavTag)
            {
                return;
            }

            _lastNavTag = tag;
            var showSettings = tag == "settings";
            var showAbout = tag == "about";

            // 从侧边栏切页时退出主机详情页
            ClearHostPageContext();
            HostPage.Visibility = Visibility.Collapsed;

            var incomingPage = showSettings ? (FrameworkElement)SettingsHost
                            : showAbout ? (FrameworkElement)AboutHost
                            : ComputersPage;

            var switched = false;
            foreach (var page in new FrameworkElement[] { ComputersPage, SettingsHost, AboutHost })
            {
                if (!ReferenceEquals(page, incomingPage) && page.Visibility == Visibility.Visible)
                {
                    SwitchPage(page, incomingPage);
                    switched = true;
                    break;
                }
            }

            // 没有任何标准页可见时（例如刚退出串流、停在主机详情页），
            // 也必须显式显示目标页，否则界面会空白
            if (!switched)
            {
                SwitchPage(null, incomingPage);
            }

            // 进设置页时刷新「主机显示缩放」的主机列表
            if (showSettings)
            {
                RefreshScaleHosts();
            }

            // 回到电脑页时重新探一遍在线状态
            if (!showSettings && !showAbout)
            {
                _ = RefreshHostStatusAsync();
            }

            Title = tag switch
            {
                "settings" => $"{Locale.T("设置")} - {App.ProductName}",
                "about" => $"{Locale.T("关于")} - {App.ProductName}",
                "help" => $"{Locale.T("帮助")} - {App.ProductName}",
                _ => App.ProductName
            };
        }
    }
    // ---------------- 显示缩放（Sunshine 扩展：/display-scale*） ----------------

    private bool _scaleApplying;
    private static readonly int[] ScalePercents = { 100, 125, 150, 175, 200, 225, 250 };

    /// <summary>设置页打开时准备缩放档位（对所有已配对电脑统一生效）。</summary>
    private void RefreshScaleHosts()
    {
        _scaleApplying = true;
        var keep = (HostScaleBox.SelectedItem as ComboBoxItem)?.Tag as int? ?? 100;
        HostScaleBox.Items.Clear();
        foreach (var percent in ScalePercents)
        {
            HostScaleBox.Items.Add(new ComboBoxItem { Content = $"{percent}%", Tag = percent });
        }
        var index = Array.IndexOf(ScalePercents, keep);
        HostScaleBox.SelectedIndex = index >= 0 ? index : 0;
        _scaleApplying = false;

        HostScaleBox.IsEnabled = _hosts.Count > 0;
        HostScaleHint.Text = _hosts.Count == 0
            ? "还没有已配对的电脑，先在「配对电脑」里添加一台。"
            : $"对所有已配对的 {_hosts.Count} 台电脑生效（主机需支持显示缩放接口）。";
    }

    private async void HostScaleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || _scaleApplying) { return; }
        if ((HostScaleBox.SelectedItem as ComboBoxItem)?.Tag is not int percent) { return; }

        var hosts = _hosts.ToList();
        if (hosts.Count == 0)
        {
            HostScaleHint.Text = "没有已配对的电脑。";
            return;
        }

        _scaleApplying = true;
        HostScaleRing.IsActive = true;
        HostScaleHint.Text = $"正在把 {hosts.Count} 台电脑的显示缩放设置为 {percent}%…";

        var ok = 0;
        var failed = new List<string>();
        foreach (var host in hosts)
        {
            var result = await System.Threading.Tasks.Task.Run(
                () => HostApi.SetDisplayScale(host.Address, percent));

            if (result is not null && result.Success)
            {
                ok++;
            }
            else
            {
                failed.Add(host.DisplayName);
            }
        }

        HostScaleRing.IsActive = false;
        _scaleApplying = false;

        HostScaleHint.Text = failed.Count == 0
            ? $"已把 {ok} 台电脑的显示缩放设置为 {percent}%。"
            : $"已设置 {ok} 台；失败 {failed.Count} 台（{string.Join("、", failed)}，可能离线或未配对）。";
    }

    /// <summary>应用卡片大小跟着整页高度走（两行排列，保持 170:240 封面比例）。</summary>
    /// <summary>把「应用卡片行数」应用到面板上（1 或 2 行），并重算卡片尺寸。</summary>
    private void ApplyAppCardRows()
    {
        var rows = _settings.AppCardRows == 1 ? 1 : 2;

        if (AppList.ItemsPanelRoot is HorizontalGridPanel panel)
        {
            _cardRowsRetries = 0;
            _lastCardRows = -1;   // 行数变了，强制重算
            _lastCardAvailable = -1;
            QueueAppCardSizeUpdate();
            return;
        }

        // 面板还没生成：只在列表已经有内容时重试，且最多 3 次（之前无上限导致主线程被灌满卡死）
        if (AppList.Items.Count == 0 || _cardRowsRetries >= 3)
        {
            return;
        }

        _cardRowsRetries++;
        DispatcherQueue.TryEnqueue(ApplyAppCardRows);
    }

    /// <summary>
    /// 合并多次 SizeChanged，用**每帧渲染**节流更新：窗口拖动缩放时 SizeChanged 每帧都来，
    /// 立刻在 Rendering 回调里算尺寸 → 卡片跟着窗口实时缩放。
    /// （之前用 DispatcherQueue 的 Low 优先级：系统拖动窗口时会话循环被压低，回调拖到松手才执行，看起来“不实时”。）
    /// </summary>
    private void QueueAppCardSizeUpdate()
    {
        _cardSizeDirty = true;
        if (_cardRenderHooked)
        {
            return;
        }

        _cardRenderHooked = true;
        CompositionTarget.Rendering += OnCardSizeRenderFrame;
    }

    private void OnCardSizeRenderFrame(object? sender, object e)
    {
        CompositionTarget.Rendering -= OnCardSizeRenderFrame;
        _cardRenderHooked = false;

        if (!_cardSizeDirty)
        {
            return;
        }

        _cardSizeDirty = false;
        UpdateAppCardSize();   // 在渲染前执行，不在布局递归里 → 不会 LayoutCycle
    }

    private void UpdateAppCardSize()
    {
        // ---- 输入：AppScroll 在 Grid 行里 Stretch，视口高只由窗口决定（不受卡片尺寸影响）----
        var scrollerH = AppScroll.ActualHeight;
        if (scrollerH <= 0)
        {
            return;   // 首次 Loaded 前无尺寸，等下一次 SizeChanged
        }

        var rows = _settings.AppCardRows == 1 ? 1 : 2;
        var columnSpacing = rows == 1 ? 28 : 12;
        var rowSpacing = columnSpacing * 1.2;   // 行距 = 列距 × 1.2：略大于列距保留层次，不再 1.5 倍那么空
        const double aspect = 170.0 / 240.0;
        var chrome = AppEntry.CardCaptionHeight;

        // 视口内可用高度：扣掉 ItemsControl 上下 Padding（XAML 里 16/10）和横向滚动条（Hidden 不占位 = 0）
        const double listPaddingX = 32;   // 左右 padding：用于算视口宽
        const double listPaddingY = 20;   // 上下 padding：用于算可用高
        var availH = scrollerH - listPaddingY - 1;   // 1 epx 取整余量，保证绝不溢出

        var slotH = (availH - (rows - 1) * rowSpacing) / rows;
        var coverH = (double)(int)Math.Floor((slotH - chrome) * (rows == 1 ? 0.6 : 1.0) / FluentCard.HoverScale);   // 去掉标题区与悬停余量；单行再乘 0.6，不让一张卡占满整屏
        coverH = Math.Clamp(coverH, 90, 320);
        var finalSlotH = coverH * FluentCard.HoverScale + chrome;   // 卡位高 = 封面 × 悬停倍数 + 标题区
        var coverW = Math.Round(coverH * aspect);

        // 校验：两行 + 行距必须放得下，否则保持上次尺寸（避免振荡）
        var panelH = rows * finalSlotH + (rows - 1) * rowSpacing;
        if (panelH > availH + 0.5)
        {
            LogDiag($"app cards: 放不下 availH={availH:F0} panelH={panelH:F0} rows={rows}");
            return;
        }

        // 死区：尺寸没有实质变化就不动（切断抖动/循环）
        if (rows == _lastCardRows && Math.Abs(finalSlotH - _lastCardAvailable) < 1.0)
        {
            return;
        }

        _lastCardRows = rows;
        _lastCardAvailable = finalSlotH;

        // ---- 输出：只写 DP / 绑定属性，不读任何 Actual* ----
        if (AppList.ItemsPanelRoot is HorizontalGridPanel panel)
        {
            var viewportW = AppScroll.ActualWidth - listPaddingX;
            if (viewportW > 0 && Math.Abs(panel.ViewportWidth - viewportW) > 0.5)
            {
                panel.ViewportWidth = viewportW;
            }

            panel.Rows = rows;
            panel.ColumnSpacing = columnSpacing;
            panel.ItemWidth = Math.Ceiling(coverW * FluentCard.HoverScale);   // 槽宽预留悬停放大量，边缘不被裁
            panel.ItemHeight = finalSlotH;
        }

        foreach (var app in AppList.Items.OfType<AppEntry>())
        {
            app.CardHeight = coverH;
            app.CardWidth = coverW;
        }

        LogDiag($"app cards: availH={availH:F0} rowGap={rowSpacing:F0} rows={rows} " +
                $"coverH={coverH:F0} coverW={coverW:F0} slotW={Math.Ceiling(coverW * FluentCard.HoverScale):F0} slotH={finalSlotH:F1} panelH={panelH:F0}");
    }
}
