using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    private bool _closeConfirmed;
    private long _splashShownMs;
    private RectInt32 _openTargetRect;
    private bool _openAnimating;
    private (string Host, bool Demo, int AppId, string? AppTitle, int HttpPortHint)? _pendingOpen;
    private string? _currentHost;
    private int _currentHostPort = 47984;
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

    public MainWindow()
    {
        Instance = this;
        InitializeComponent();

        Title = "Moonlight For PC";
        TitleText.Text = "Moonlight For PC";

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

        // 单行卡片的两侧渐隐：滚动/改尺寸时重算每张卡的透明度
        AppScroll.ViewChanged += (_, _) => UpdateEdgeFade();
        AppScroll.SizeChanged += (_, _) => QueueAppCardSizeUpdate();
        HostPage.SizeChanged += (_, _) => QueueAppCardSizeUpdate();
        AppScroll.SizeChanged += (_, _) => UpdateEdgeFade();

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
        _statusLabels.Clear();

        foreach (var host in _hosts)
        {
            var card = BuildCard(host, "检测中…", out var statusText);
            DeviceList.Items.Add(card);
            _statusLabels[HostKey(host)] = statusText;
        }

        _ = RefreshHostStatusAsync();
        RefreshDiscoveredHostCards();
    }

    /// <summary>在线状态的键：同 IP 不同端口是不同机器，不能用地址单独当键。</summary>
    private static string HostKey(HostEntry host) => $"{host.Address}:{host.Port}";

    private FrameworkElement BuildCard(HostEntry host, string status, out TextBlock statusText)
    {
        var icon = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(12),
            // 统一灰色底（微软商店那种中性配色），靠图标本身区分
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 58, 58, 58)),
            Child = new FontIcon
            {
                Glyph = "\uE7F4",     // 统一用 PC 图标，底色区分设备
                FontSize = 26,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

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
        slot.Tapped += DeviceCard_Tapped;
        slot.RightTapped += DeviceCard_RightTapped;
        return slot;
    }

    // ---------------- 主动局域网发现（mDNS） ----------------

    /// <summary>进入电脑页时自动查询，手动「重新发现」也走这里；新查询会取消旧查询，旧结果不覆盖界面。</summary>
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
        LanDiscoveryRetryButton.IsEnabled = false;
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
        LanDiscoveryRetryButton.IsEnabled = true;
        _lanDiscoveryApplied = true;
        _lanDiscoveryInterfaces = result.InterfaceCount;
        _lanDiscoveryError = result.Error;
        _discoveredLanHosts = result.Hosts.ToList();
        var (newCount, movedCount, hiddenKnownCount) = RefreshDiscoveredHostCards();

        LogDiag($"lan-discovery: done interfaces={result.InterfaceCount} packets={result.PacketsReceived} " +
                $"queriesSent={result.QueriesSent} hosts={result.Hosts.Count} new={newCount} moved={movedCount} " +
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
        LanDiscoveryRetryButton.IsEnabled = true;
    }

    /// <summary>按当前已配对列表重新过滤已经拿到的发现快照（配对成功/删除电脑后不需要重新发网络请求）。</summary>
    private (int NewCount, int MovedCount, int HiddenKnownCount) RefreshDiscoveredHostCards()
    {
        var newCount = 0;
        var movedCount = 0;
        var hiddenKnownCount = 0;
        if (!_lanDiscoveryApplied)
        {
            return (0, 0, 0);
        }

        DiscoveredList.Items.Clear();
        foreach (var host in _discoveredLanHosts)
        {
            var endpoint = host.HttpPort == 47989 ? host.Address : $"{host.Address}:{host.HttpPort}";
            if (_hosts.Any(h => h.Port == host.HttpPort &&
                                h.AllAddresses.Any(a => string.Equals(a, host.Address, StringComparison.OrdinalIgnoreCase))))
            {
                hiddenKnownCount++;
                continue;
            }

            var knownName = IsKnownLanName(host);
            var status = knownName
                ? $"已配对 · 新地址 {endpoint} · 点击更新"
                : $"未配对 · {endpoint} · 点击配对";
            if (knownName)
            {
                movedCount++;
            }
            else
            {
                newCount++;
            }

            DiscoveredList.Items.Add(BuildDiscoveredCard(host, status, DiscoveredList.Items.Count));
            LogDiag($"lan-discovery: host {host.DisplayName} {endpoint} hostname={host.HostName} " +
                    $"instance={host.InstanceName} knownName={knownName}");
        }

        if (_lanDiscoveryError.Length > 0 && _discoveredLanHosts.Count == 0)
        {
            LanDiscoveryStatus.Text = _lanDiscoveryError;
        }
        else if (newCount == 0 && movedCount == 0)
        {
            LanDiscoveryStatus.Text = hiddenKnownCount > 0
                ? $"已发现 {hiddenKnownCount} 台已配对设备"
                : $"未发现待配对设备 · {_lanDiscoveryInterfaces} 个接口";
        }
        else if (newCount == 0)
        {
            LanDiscoveryStatus.Text = $"发现 {movedCount} 台地址已变化";
        }
        else
        {
            LanDiscoveryStatus.Text = $"发现 {newCount} 台待配对设备" +
                                      (movedCount > 0 ? $" · {movedCount} 台地址已变化" : string.Empty);
        }

        return (newCount, movedCount, hiddenKnownCount);
    }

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

    private FrameworkElement BuildDiscoveredCard(LanDiscoveredHost host, string status, int index)
    {
        var icon = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 58, 58, 58)),
            Child = new FontIcon
            {
                Glyph = "\uE7F4",
                FontSize = 26,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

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

        var addIcon = new FontIcon
        {
            Glyph = "\uE710",
            FontSize = 18,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(icon);
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        Grid.SetColumn(addIcon, 2);
        row.Children.Add(addIcon);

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
        ToolTipService.SetToolTip(slot, $"点击配对 {host.DisplayName}（{host.Address}:{host.HttpPort}）");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slot,
            $"配对 {host.DisplayName}，{host.Address}，端口 {host.HttpPort}");
        return slot;
    }

    private void DiscoveredCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LanDiscoveredHost host })
        {
            _ = StartPairingAsync(host.Address, host.HttpPort);
        }
    }

    private void LanDiscoveryRetryButton_Click(object sender, RoutedEventArgs e)
    {
        StartLanDiscovery();
    }

    /// <summary>电脑页的「刷新」按钮：重新探测所有主机的在线状态（探测期间转圈并禁用按钮）。</summary>
    private async void RefreshHostsButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshHostsButton.IsEnabled = false;
        HostsProbeRing.IsActive = true;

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

        await dialog.ShowAsync();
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
            }.ShowAsync();
            return;
        }

        var ok = WakeOnLan.Send(mac);
        await new ContentDialog
        {
            Title = "远程唤醒",
            Content = new TextBlock { Text = ok ? $"已向 {mac} 发送魔术包。" : "发送失败，请检查网络/防火墙。", TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "好",
            XamlRoot = RootGrid.XamlRoot,
        }.ShowAsync();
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

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _hosts.Remove(host);
        HostStore.Save(_hosts);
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
        _currentHost = host.Address;
        _currentHostPort = host.HttpsPort;
        SettingsHost.Visibility = Visibility.Collapsed;
        SwitchPage(ComputersPage, HostPage);
        HostTitle.Text = host.DisplayName;
        HostStatus.Text = "正在连接…";
        HostMessage.Text = string.Empty;
        AppList.ItemsSource = null;

        // 同一台电脑可能登记了多个地址（换 IP、又加了域名）：用第一个可达的那条去连
        var reachable = await ProbeHostEntryAsync(host, 1500) ?? host.Address;
        if (!string.Equals(reachable, host.Address, StringComparison.OrdinalIgnoreCase))
        {
            LogDiag($"host 多地址：{host.Address} 不在线，改用 {reachable}（{host.DisplayName}）");
        }

        _currentHost = reachable;
        await LoadAppsAsync(reachable, host.HttpsPort);

        // 用户可能已经切走（探测期间）——别把状态写回别的主机
        if (!string.Equals(_currentHost, reachable, StringComparison.OrdinalIgnoreCase))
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

        var current = await Task.Run(() => HostApi.GetCurrentGame(host, _currentHostPort));

        // 等的时候可能已经换主机/离开页面
        if (!string.Equals(_currentHost, host, StringComparison.OrdinalIgnoreCase) ||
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

        HostLoading.IsActive = true;
        HostMessage.Text = "正在读取应用列表…";
        HostStatus.Text = string.Empty;

        var result = await Task.Run(() => HostApi.GetAppList(host, httpsPort));

        LogDiag($"LoadApps: host={host} success={result.Success} apps={result.Apps.Count} hostVisible={HostPage.Visibility}");

        // 等的时候用户可能已经返回或换了主机：别把列表清空留在界面上
        if (!string.Equals(_currentHost, host, StringComparison.OrdinalIgnoreCase) ||
            HostPage.Visibility != Visibility.Visible)
        {
            HostLoading.IsActive = false;
            if (previous is not null && AppList.ItemsSource is null)
            {
                AppList.ItemsSource = previous;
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
        DispatcherQueue.TryEnqueue(UpdateEdgeFade);   // 等布局完成再算位置

        if (result.Success)
        {
            _ = LoadBoxArtAsync(host, result.Apps, httpsPort);
        }
    }

    /// <summary>逐张拉主机的封面图（3 路上限）；离开页面或换主机就停。</summary>
    private async Task LoadBoxArtAsync(string host, IReadOnlyList<AppEntry> apps, int httpsPort = 47984)
    {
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

    private void HostBackButton_Click(object sender, RoutedEventArgs e)
    {
        _currentHost = null;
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

        // 正在运行的卡片：先问要做什么（恢复串流 / 结束主机上的应用）
        if (app.IsRunning)
        {
            ShowRunningAppMenu(element, host, app, e.GetPosition(element));
            return;
        }

        // 主机上已有别的应用在跑：问是恢复它，还是结束它并启动这张卡片
        try
        {
            var current = await Task.Run(() => HostApi.GetCurrentGame(host, _currentHostPort));
            if (current > 0 && current != app.Id)
            {
                var running = (AppList.ItemsSource as IEnumerable<AppEntry>)?.FirstOrDefault(a => a.Id == current);
                ShowSwitchAppMenu(element, host, running, app, e.GetPosition(element));
                return;
            }
        }
        catch
        {
            // 查询失败就按普通启动走
        }

        OpenStreamWindow(host, demo: false, app.Id, app.Title);
    }

    /// <summary>主机已有应用在跑时点别的卡片：恢复运行中的应用 / 结束它并启动新应用。</summary>
    private void ShowSwitchAppMenu(FrameworkElement target, string host, AppEntry? running, AppEntry targetApp,
                                   Windows.Foundation.Point position)
    {
        var flyout = new MenuFlyout();

        var runningTitle = running?.Title ?? "正在运行的应用";
        var runningId = running?.Id ?? 0;

        var resume = new MenuFlyoutItem
        {
            Text = $"恢复运行中的应用（{runningTitle}）",
            Icon = new FontIcon { Glyph = "\uE768" },
        };
        resume.Click += (_, _) => OpenStreamWindow(host, demo: false,
            runningId > 0 ? runningId : targetApp.Id, runningTitle);

        var switchTo = new MenuFlyoutItem
        {
            Text = $"退出当前应用并启动「{targetApp.Title}」",
            Icon = new FontIcon { Glyph = "\uE71A" },
        };
        switchTo.Click += async (_, _) =>
        {
            HostStatus.Text = $"正在结束「{runningTitle}」…";
            try
            {
                await Task.Run(() => HostApi.CancelRunningApp(host, _currentHostPort));
            }
            catch { }

            await Task.Delay(600);   // 给主机一点时间回收会话
            OpenStreamWindow(host, demo: false, targetApp.Id, targetApp.Title);
        };

        flyout.Items.Add(resume);
        flyout.Items.Add(switchTo);

        flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    /// <summary>运行中卡片的菜单：恢复串流 / 让主机退出当前应用。</summary>
    private void ShowRunningAppMenu(FrameworkElement target, string host, AppEntry app, Windows.Foundation.Point position)
    {
        var flyout = new MenuFlyout();

        var resume = new MenuFlyoutItem
        {
            Text = "恢复串流",
            Icon = new FontIcon { Glyph = "\uE768" },   // ▶
        };
        resume.Click += (_, _) => OpenStreamWindow(host, demo: false, app.Id, app.Title);

        var stop = new MenuFlyoutItem
        {
            Text = "退出当前应用并结束串流",
            Icon = new FontIcon { Glyph = "\uE71A" },   // 取消
        };
        stop.Click += async (_, _) => await EndRunningAppAsync(host, app);

        flyout.Items.Add(resume);
        flyout.Items.Add(stop);

        flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    /// <summary>让主机结束当前应用（Sunshine /cancel），然后把"运行中"标记刷新掉。</summary>
    private async Task EndRunningAppAsync(string host, AppEntry app)
    {
        HostStatus.Text = $"正在让主机退出「{app.Title}」…";

        bool ok;
        try
        {
            ok = await Task.Run(() => HostApi.CancelRunningApp(host, _currentHostPort));
        }
        catch
        {
            ok = false;
        }

        if (!string.Equals(_currentHost, host, StringComparison.OrdinalIgnoreCase)) { return; }

        HostStatus.Text = ok ? $"已请求主机退出「{app.Title}」" : $"让主机退出「{app.Title}」失败";
        await RefreshRunningFlagsAsync(host);
    }

    /// <summary>
    /// 两侧渐隐：按卡片在视口里露出的比例给透明度（完全在视口里 = 1，
    /// 被边缘裁掉越多越淡），滚动时实时更新，视觉上就是两端淡出。
    /// </summary>
    /// <summary>
    /// 滚动区两侧渐隐：贴边的一侧淡出覆盖层（Opacity 跟着滚动距离过渡），
    /// 滚到最左/最右时对应那侧完全不显示。
    /// </summary>
    /// <summary>
    /// 两侧渐隐：按卡片在视口里露出的比例给透明度（完全在视口里 = 1，
    /// 被边缘裁掉越多越淡），滚动时实时更新，视觉上就是两端淡出。
    /// </summary>
    private void UpdateEdgeFade()
    {
        var viewport = AppScroll.ActualWidth;
        if (viewport <= 1)
        {
            return;
        }

        foreach (var item in AppList.Items)
        {
            if (AppList.ContainerFromItem(item) is not FrameworkElement container)
            {
                continue;
            }

            var left = container.TransformToVisual(AppScroll).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var width = container.ActualWidth;
            if (width <= 0)
            {
                continue;
            }

            var visible = Math.Min(left + width, viewport) - Math.Max(left, 0);
            var fraction = Math.Clamp(visible / width, 0, 1);

            // smoothstep，进出边缘时过渡更软
            container.Opacity = fraction * fraction * (3 - 2 * fraction);
        }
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
            var window = new StreamWindow(host, demo, MakeStreamSettings(host, httpPortHint), appId, appTitle);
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
    private StreamSettings MakeStreamSettings(string host, int httpPortHint = 0)
    {
        var copy = _settings.Clone();

        // 不能用当前页面残留的 _currentHost/_currentHostPort：ML_AUTOSTART 自动启动串流时
        // 根本没进过主机页（_currentHost 为 null、_currentHostPort 是默认值），旧代码按空地址查 pin
        // 永远查不到 → 串流被 native 的 pin 校验直接挡掉（还会误提示"删除后重新配对"）。
        // 这里按实际目标 host 在电脑列表里找条目，用条目的 HTTP 端口 + 实际目标 host 查 pin。
        var entry = FindHostForTarget(host, httpPortHint);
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
        }
        catch (Exception ex)
        {
            LogDiag($"main window show failed: {ex.Message}");
        }

        // 关闭串流后不主动切回主页：保留关闭前所在的页面（通常是主机详情页）。
        // 只有当前页不可见时才回退到电脑页兜底。
        if (_activePage is not { } current || current.Visibility != Visibility.Visible)
        {
            _currentHost = null;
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

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || double.IsNaN(box.Value))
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

    private bool _updateChecking;

    private sealed record ReleaseAsset(string Name, string Url);
    private sealed record ReleaseInfo(string Tag, string HtmlUrl, string Body, List<ReleaseAsset> Assets);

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
        AboutUpdateStatus.Text = "正在检查更新…";

        try
        {
            var rel = await FetchLatestReleaseAsync();
            if (rel is null)
            {
                AboutUpdateStatus.Text = string.Empty;
                await ShowInfoDialogAsync("检查更新失败", "无法访问 GitHub，请检查网络（或代理）后重试。");
                return;
            }

            var remote = ParseVersion(rel.Tag);
            var local = ParseVersion(AppVersion.Current);
            var isNewer = remote is not null && local is not null && remote > local;
            LogDiag($"update check: local={AppVersion.Current} remote={rel.Tag} result={(isNewer ? "new" : "up-to-date")}");

            if (!isNewer)
            {
                AboutUpdateStatus.Text = string.Empty;
                await ShowInfoDialogAsync("已是最新版本", $"当前版本 v{AppVersion.Current}，没有可用更新。");
                return;
            }

            AboutUpdateStatus.Text = $"发现新版本 {rel.Tag}";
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
            await ShowInfoDialogAsync("检查更新失败", ex.Message);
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
                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url))
                    {
                        assets.Add(new ReleaseAsset(name, url));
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
        var body = string.IsNullOrWhiteSpace(rel.Body) ? "（该版本未提供更新说明）" : TrimReleaseBody(rel.Body);
        var dialog = new ContentDialog
        {
            Title = $"发现新版本 {rel.Tag}",
            Content = new ScrollViewer
            {
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = body,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                },
            },
            PrimaryButtonText = "下载并安装",
            SecondaryButtonText = "打开 GitHub",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        return (await dialog.ShowAsync()) switch
        {
            ContentDialogResult.Primary => "download",
            ContentDialogResult.Secondary => "github",
            _ => "cancel",
        };
    }

    private static string TrimReleaseBody(string body)
    {
        var text = body.Replace("\r\n", "\n").Trim();
        return text.Length > 1500 ? text[..1500] + "\n\n…（完整说明见 GitHub）" : text;
    }

    private async Task ShowInfoDialogAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "确定",
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    /// <summary>下载安装包到临时目录，完成后可立即运行。</summary>
    private async Task DownloadInstallerAsync(ReleaseInfo rel)
    {
        var asset = rel.Assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (asset is null)
        {
            AboutUpdateStatus.Text = string.Empty;
            await ShowInfoDialogAsync("没有可下载的安装包", "该版本未提供安装包，请到 GitHub 页面手动下载。");
            return;
        }

        // 每次用独立子目录：同名旧目录可能属于别的账户/被占用，直接写会 Access denied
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
                dir = System.IO.Path.Combine(baseDir, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                System.IO.Directory.CreateDirectory(dir);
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
            await ShowInfoDialogAsync("无法准备下载目录", "本地数据目录和临时目录都不可写，请到 GitHub 页面手动下载。");
            return;
        }
        var file = System.IO.Path.Combine(dir, asset.Name);

        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MoonlightForPC/" + AppVersion.Current);

            using var resp = await http.GetAsync(asset.Url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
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
                    AboutUpdateStatus.Text = total > 0
                        ? $"正在下载 {read * 100.0 / total:F0}%（{read / 1048576.0:F1} / {total / 1048576.0:F1} MB）"
                        : $"正在下载 {read / 1048576.0:F1} MB";
                }
            }

            // 校验完整性：网络/代理中断时流会提前 EOF，不检查就会把半截安装包当成功
            if (total > 0 && read != total)
            {
                try { System.IO.File.Delete(file); } catch { }
                AboutUpdateStatus.Text = string.Empty;
                LogDiag($"update: incomplete {read}/{total} bytes");
                await ShowInfoDialogAsync("下载不完整",
                    $"只收到 {read / 1048576.0:F1} MB / {total / 1048576.0:F1} MB，可能网络中断或被代理截断。请重试，或到 GitHub 页面手动下载。");
                return;
            }

            AboutUpdateStatus.Text = "下载完成，正在启动安装程序…";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
            AboutUpdateStatus.Text = "安装程序已启动";
        }
        catch (Exception ex)
        {
            LogDiag($"update: download failed {ex.Message}");
            AboutUpdateStatus.Text = string.Empty;
            await ShowInfoDialogAsync("下载失败", ex.Message + "\n\n可到 GitHub 页面手动下载。");
        }
    }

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

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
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
        ResolutionBox.Items.Add(new ComboBoxItem { Content = "本机分辨率", Tag = (0, 0) });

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
        XboxGamepadSwitch.IsOn = _settings.XboxGamepadEnabled;
        DualSenseGamepadSwitch.IsOn = _settings.DualSenseGamepadEnabled;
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
        _streamWindow?.ApplyStreamSettings(_settings.Width, _settings.Height, _settings.BitrateKbps, _settings.FullScreen);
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
            _streamWindow?.ApplyStreamSettings(resolution: null, bitrate: kbps);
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

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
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
        _streamWindow?.ApplyStreamSettings(_settings.Width, _settings.Height, _settings.BitrateKbps, _settings.FullScreen);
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

    private void XboxGamepadSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        // 只在本次保存设置；正在进行的串流使用启动时的快照，下次开始串流生效。
        _settings.XboxGamepadEnabled = XboxGamepadSwitch.IsOn;
        PersistSettings(XboxGamepadSwitch.IsOn ? "Xbox 手柄：开（下次串流生效）" : "Xbox 手柄：关（下次串流生效）");
    }

    private void DualSenseGamepadSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady)
        {
            return;
        }

        _settings.DualSenseGamepadEnabled = DualSenseGamepadSwitch.IsOn;
        PersistSettings(DualSenseGamepadSwitch.IsOn ? "DualSense 手柄：开（下次串流生效）" : "DualSense 手柄：关（下次串流生效）");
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

            await dialog.ShowAsync();
        }
        catch
        {
            // 弹不出来就算了，别把异常抛到 UI 线程
        }
    }

    private void PersistSettings(string summary)
    {
        _settings.Save();
        SettingsStatusText.Text = $"已保存：{summary}";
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
        XboxGamepadSwitch.IsOn = defaults.XboxGamepadEnabled;
        DualSenseGamepadSwitch.IsOn = defaults.DualSenseGamepadEnabled;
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
        _settings.XboxGamepadEnabled = defaults.XboxGamepadEnabled;
        _settings.DualSenseGamepadEnabled = defaults.DualSenseGamepadEnabled;
        _settings.QuitAfterStream = defaults.QuitAfterStream;
        _settings.Save();

        UpdateBitrateText();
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

        await dialog.ShowAsync();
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

    // 设置页滚动：保持 ScrollViewer 原生行为（框架内部 ScrollPresenter 会用 handledEventsToo
    // 处理滚轮，自定义接管会与它叠加，出现反向跳动/抽搐）。

    // ---------------- 设置页自绘滚动（参考 Ghost-Downloader 的平滑滚动） ----------------
    // 唯一状态是"滚动条的值 + 内容平移"，滚轮只改目标值，动画负责插值。
    // 用 TranslateTransform 平移（参与命中测试），不用 ScrollViewer（避免滚轮被框架重复处理）。
    private double _settingsTarget;
    private bool _settingsAnimating;
    private bool _refreshingSettingsRange;
    private double _lastSettingsPageHeight;
    private long _settingsLastWheelTick;
    private double _settingsWheelSpeed;
    private DispatcherTimer? _settingsWheelStopTimer;
    private DispatcherTimer? _settingsAnimTimer;

    private void InitSettingsSmoothScroll()
    {
        _settingsWheelStopTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _settingsWheelStopTimer.Tick += (_, _) =>
        {
            _settingsWheelStopTimer?.Stop();
            ApplySettingsInertia();
        };

        _settingsAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _settingsAnimTimer.Tick += (_, _) => SettingsAnimStep();
    }

    private double SettingsScrollMax()
    {
        var viewport = SettingsViewport.ActualHeight;
        var content = SettingsPage.ActualHeight;
        if (double.IsNaN(viewport) || double.IsNaN(content) || viewport <= 0 || content <= viewport)
        {
            return 0;
        }

        return content - viewport;
    }

    private void SettingsHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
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
        // 防重入：本方法会改 ScrollBar.Maximum/Visibility，可能再次触发 SizeChanged
        if (_refreshingSettingsRange)
        {
            return;
        }

        _refreshingSettingsRange = true;
        try
        {
            SettingsViewport.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, SettingsHost.ActualWidth, SettingsHost.ActualHeight),
            };

            var max = SettingsScrollMax();
            SettingsScrollBar.Maximum = Math.Max(0, max);
            SettingsScrollBar.ViewportSize = Math.Max(1, SettingsHost.ActualHeight);
            SettingsScrollBar.Visibility = max > 0.5 ? Visibility.Visible : Visibility.Collapsed;

            LogDiag($"scroll range: host={SettingsHost.ActualWidth:F0}x{SettingsHost.ActualHeight:F0} " +
                    $"page={SettingsPage.ActualWidth:F0}x{SettingsPage.ActualHeight:F0} max={max:F0} " +
                    $"barVis={SettingsScrollBar.Visibility}");

            if (_settingsTarget > max)
            {
                _settingsTarget = max;
            }

            // 直接落位，不走 ApplySettingsOffset（避免再触发刷新链）
            _settingsAnimTimer?.Stop();
            _settingsAnimating = false;
            SettingsTranslate.Y = -_settingsTarget;

            _settingsAnimating = true;
            SettingsScrollBar.Value = Math.Clamp(_settingsTarget, 0, Math.Max(0, SettingsScrollBar.Maximum));
            _settingsAnimating = false;
        }
        finally
        {
            _refreshingSettingsRange = false;
        }
    }

    // ---------------- 设置页触屏/触控笔拖动 ----------------
    // 自绘滚动为了平滑手感放弃了 ScrollViewer，于是触屏拖动要自己补：
    // 拖动直接跟手（无动画），滚轮与滚动条两条路径保持不变。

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

        _settingsTouchActive = true;
        _settingsTouchMoved = false;
        _settingsTouchPointerId = e.Pointer.PointerId;
        _settingsTouchStartY = e.GetCurrentPoint(SettingsViewport).Position.Y;
        _settingsTouchStartOffset = _settingsTarget;
        _settingsTouchLastY = _settingsTouchStartY;
        _settingsTouchLastTick = Environment.TickCount64;
        _settingsTouchVelocity = 0;
        SettingsViewport.CapturePointer(e.Pointer);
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
        _settingsTarget = offset;
        ApplySettingsOffset(offset, animate: false);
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

        // 惯性：松手后按速度再滑一段（离手立刻停会显得发飘）
        if (Math.Abs(velocity) < 0.02)
        {
            return;   // 慢慢松手 = 就地停住
        }

        var max = SettingsScrollMax();
        if (max <= 0)
        {
            return;
        }

        var glide = Math.Clamp(-velocity * 300.0, -600.0, 600.0);
        var target = Math.Clamp(_settingsTarget + glide, 0, max);
        _settingsTarget = target;
        ApplySettingsOffset(target, animate: true);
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

    private void SettingsPage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(SettingsHost).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;

        var max = SettingsScrollMax();
        LogDiag($"scroll wheel: delta={delta} max={max:F0} target={_settingsTarget:F0} " +
                $"page={SettingsPage.ActualHeight:F0} host={SettingsHost.ActualHeight:F0}");

        if (max <= 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        var dt = Math.Max(8.0, now - _settingsLastWheelTick);
        _settingsLastWheelTick = now;

        // 以目标值为基准累加（动画中也能连续加速）
        var step = delta * 0.85;   // 每格 102px（原来 132px）：连续滑动时不会一下子飞过好几项
        _settingsWheelSpeed = -step / dt;
        _settingsTarget = Math.Clamp(_settingsTarget - step, 0, max);

        ApplySettingsOffset(_settingsTarget, animate: true);

        _settingsWheelStopTimer?.Stop();
        _settingsWheelStopTimer?.Start();
    }

    private void ApplySettingsInertia()
    {
        if (SettingsHost.Visibility != Visibility.Visible)
        {
            return;
        }

        if (Math.Abs(_settingsWheelSpeed) < 0.2)
        {
            return;
        }

        var max = SettingsScrollMax();
        if (max <= 0)
        {
            return;
        }

        var speed = Math.Clamp(_settingsWheelSpeed, -1.0, 1.0);   // 连续滚动时别越滚越快
        var glide = Math.Clamp(speed * 130.0, -200.0, 200.0);

        _settingsTarget = Math.Clamp(_settingsTarget + glide, 0, max);
        ApplySettingsOffset(_settingsTarget, animate: true);
    }

    /// <summary>拖动滚动条：直接跟手，不做动画。</summary>
    private void SettingsScrollBar_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingsAnimating)
        {
            return;   // 动画自己驱动的值变化，不回灌
        }

        var max = SettingsScrollMax();
        _settingsTarget = Math.Clamp(e.NewValue, 0, Math.Max(0, max));
        ApplySettingsOffset(_settingsTarget, animate: false);
    }

    /// <summary>把偏移应用到内容平移 + 滚动条位置。</summary>
    private void ApplySettingsOffset(double offset, bool animate)
    {
        _settingsTarget = offset;
        var to = -offset;

        if (!animate || Math.Abs(SettingsTranslate.Y - to) < 0.5)
        {
            _settingsAnimTimer?.Stop();
            _settingsAnimating = false;
            SettingsTranslate.Y = to;
            SyncSettingsScrollBar(offset);
            return;
        }

        _settingsAnimTimer?.Stop();

        // 用 XAML 的 DoubleAnimation（渲染层插值）代替 UI 线程定时器逐帧 set
        var duration = Math.Clamp(160.0 + Math.Abs(to - SettingsTranslate.Y) * 0.35, 160, 300);
        var easing = new Microsoft.UI.Xaml.Media.Animation.CubicEase
        {
            EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
        };

        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

        // 1) 内容平移
        // 不设 From：让动画系统从属性当前值接续（动画值不写回属性，
        // 设 From = SettingsTranslate.Y 拿到的是上一段动画的终点，快速反向时会先跳回去再滑）
        var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
            EasingFunction = easing,
            EnableDependentAnimation = true,     // TranslateTransform.Y 属于依赖动画
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, SettingsTranslate);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "Y");
        sb.Children.Add(slide);

        // 2) 滚动条滑块同步动画（否则滚动条只在收尾时跳一下）
        var barTo = Math.Clamp(offset, 0, Math.Max(0, SettingsScrollBar.Maximum));
        if (Math.Abs(SettingsScrollBar.Value - barTo) > 0.5)
        {
            var bar = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                To = barTo,
                Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
                EasingFunction = easing,
                EnableDependentAnimation = true,   // RangeBase.Value 也是依赖属性
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(bar, SettingsScrollBar);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(bar, "Value");
            sb.Children.Add(bar);
        }

        _settingsAnimating = true;
        sb.Completed += (_, _) =>
        {
            _settingsAnimating = false;
            SettingsTranslate.Y = to;
            SyncSettingsScrollBar(offset);
        };
        sb.Begin();
    }

    private void SettingsAnimStep()
    {
        // 已改为 Storyboard 驱动，保留空实现防止旧调用点报错
    }

    private void SyncSettingsScrollBar(double offset)
    {
        try
        {
            _settingsAnimating = true;   // 防止 ValueChanged 回灌
            SettingsScrollBar.Value = Math.Clamp(offset, 0, Math.Max(0, SettingsScrollBar.Maximum));
        }
        catch
        {
        }
        finally
        {
            _settingsAnimating = _settingsAnimTimer?.IsEnabled == true;
        }
    }

    private void SwitchPage(FrameworkElement? outgoing, FrameworkElement incoming)
    {
        // 出页立即隐藏：两页不会重叠；入场动画交给 XAML 的 EntranceThemeTransition
        if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
        {
            outgoing.Visibility = Visibility.Collapsed;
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

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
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
            _currentHost = null;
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
                "settings" => "设置 - Moonlight For PC",
                "about" => "关于 - Moonlight For PC",
                "help" => "帮助 - Moonlight For PC",
                _ => "Moonlight For PC"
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
