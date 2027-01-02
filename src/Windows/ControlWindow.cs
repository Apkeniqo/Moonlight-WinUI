using System;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace MoonlightWinUI;

/// <summary>
/// 串流页的「传输控制」弹窗：无标题栏、始终置顶、显示在视频之上；
/// 两栏布局（左：分辨率 / 码率滑块；右：全屏），点外面（失去焦点）自动关闭。
/// </summary>
internal sealed partial class ControlWindow : Window
{
    private readonly StreamSettings _settings;
    private readonly Action<(int Width, int Height)?, int, bool?> _apply;
    private readonly string _host;

    // 主机显示缩放（Sunshine 扩展：/display-scale*）
    private ComboBox? _hostScale;
    private ProgressRing? _hostScaleRing;
    private TextBlock? _hostScaleHint;
    private DisplayScaleInfo? _scaleInfo;
    private bool _scaleApplying;
    private int _scaleGeneration;
    private Task _scaleWrite = Task.CompletedTask;
    private (int Width, int Height)? _pendingResolution;

    private readonly ComboBox _resolution = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Slider _bitrate = new() { Minimum = 1, Maximum = 1000, StepFrequency = 1 };
    private readonly NumberBox _bitrateInput = new()
    {
        Minimum = 1, Maximum = 1000, SmallChange = 1, LargeChange = 10,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
    };
    private readonly LanguageBindings _labels = new();
    internal void RefreshLanguage()
    {
        if (_closed) return;
        Title = Locale.T("传输控制");
        _labels.Refresh();
    }

    private readonly TextBlock _bitrateText = Label(string.Empty);
    private readonly TextBlock _resolutionText = Label(string.Empty);
    private readonly Flyout _confirmExit = new();
    private bool _shown;
    private int _showGeneration;
    private readonly ToggleSwitch _fullScreen = new() { Header = "全屏", OnContent = "开", OffContent = "关" };

    private const int BorderNone = unchecked((int)0xFFFFFFFE);   // DWMWA_COLOR_NONE
    private const int CornerRound = 2;                            // DWMWCP_ROUND
    private const int HwndTopmost = -1;      // HWND_TOPMOST
    private const int HwndNoTopmost = -2;    // HWND_NOTOPMOST
    private const uint SwpNoMove = 0x0002, SwpNoSize = 0x0001, SwpNoActivate = 0x0010;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);


    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    private ComboBoxItem? _appliedResolution;
    private bool _closing;
    private bool _closed;   // Closed 之后所有定时器回调必须立刻退出
    private Microsoft.UI.Xaml.Controls.Grid? _root;
    private Microsoft.UI.Xaml.Media.ScaleTransform? _scale;

    /// <summary>关闭前回调（用来先停止原生跟随，避免关闭瞬间被挪位）。</summary>
    public Action? BeforeClose;

    /// <summary>「退出串流」：停掉串流、回到主窗口。</summary>
    public Action? QuitStream;

    /// <summary>「退出并结束串流」：向主机发 /cancel 结束会话/应用，再关窗（Moonlight 不退出）。</summary>
    public Action? QuitStreamAndExit;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _focusWatch;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
    private long _shownAt;
    private bool _seenActivated;

    public ControlWindow(StreamSettings settings, Action<(int Width, int Height)?, int, bool?> applyAction, string host = "")
    {
        _settings = settings;
        _apply = applyAction;
        _host = host ?? string.Empty;

        Title = Locale.T("传输控制");

        var root = new Grid
        {
            Padding = new Thickness(18),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 32, 32, 32)),
        };

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var title = new TextBlock
        {
            Text = "传输控制",
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
            Margin = new Thickness(0, 0, 0, 14),
        };
        Grid.SetColumnSpan(title, 2);
        root.Children.Add(title);

        // 左栏：分辨率 + 码率
        var left = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 12, 0) };

        // 与设置页保持一致：本机分辨率 + 标准列表 + 自定义
        _resolution.Items.Add(new ComboBoxItem { Content = "本机分辨率", Tag = (0, 0) });

        foreach (var res in StreamSettings.Resolutions)
        {
            _resolution.Items.Add(new ComboBoxItem { Content = $"{res.Width} × {res.Height}", Tag = res });
        }

        foreach (var custom in _settings.CustomResolutions)
        {
            var parts = custom.Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out var cw) && int.TryParse(parts[1], out var ch))
            {
                _resolution.Items.Add(new ComboBoxItem { Content = $"{cw} × {ch}", Tag = (cw, ch) });
            }
        }

        left.Children.Add(Label("分辨率"));
        left.Children.Add(_resolution);
        left.Children.Add(_resolutionText);
        left.Children.Add(Label("码率（Mbps）"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_bitrateInput, "码率（Mbps）");
        _bitrate.ValueChanged += (_, e) => _bitrateInput.Value = e.NewValue;
        _bitrateInput.ValueChanged += (_, e) =>
        {
            var value = double.IsNaN(e.NewValue) ? _bitrate.Value : Math.Round(e.NewValue);
            _bitrate.Value = value;
            if (_bitrateInput.Value != _bitrate.Value) { _bitrateInput.Value = _bitrate.Value; }
        };
        left.Children.Add(_bitrateInput);
        left.Children.Add(_bitrate);
        left.Children.Add(_bitrateText);

        // 右栏：全屏 + 说明
        var right = new StackPanel { Spacing = 8 };
        _fullScreen.Toggled += (_, _) => Diag($"toggle 全屏={_fullScreen.IsOn} t={Environment.TickCount64}");
        right.Children.Add(_fullScreen);

        // 主机显示缩放（DPI）：主机支持时可直接改，立即生效、不需要重连
        var scaleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        scaleRow.Children.Add(Label("主机缩放"));
        _hostScale = new ComboBox { Width = 110, IsEnabled = false, PlaceholderText = "读取…" };
        _hostScale.SelectionChanged += HostScale_SelectionChanged;
        scaleRow.Children.Add(_hostScale);
        _hostScaleRing = new ProgressRing
        {
            Width = 16,
            Height = 16,
            IsActive = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        scaleRow.Children.Add(_hostScaleRing);
        right.Children.Add(scaleRow);

        _hostScaleHint = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.55,
            Foreground = new SolidColorBrush(Colors.White),
            TextWrapping = TextWrapping.Wrap,
        };
        right.Children.Add(_hostScaleHint);
        right.Children.Add(new TextBlock
        {
            Text = "分辨率热切换，码率由主机确认后保存。",
            FontSize = 12,
            Opacity = 0.6,
            Foreground = new SolidColorBrush(Colors.White),
            TextWrapping = TextWrapping.Wrap,
        });

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        body.Children.Add(left);
        body.Children.Add(right);
        Grid.SetRow(body, 1);
        Grid.SetColumnSpan(body, 2);
        root.Children.Add(body);

        // 底部按钮
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };

        var apply = new Button
        {
            Content = "应用",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        apply.Click += (_, _) => ApplyAndKeepOpen();

        var close = new Button { Content = "关闭" };
        close.Click += (_, _) => QueueClose();

        var quitStream = new Button { Content = "仅断开" };
        quitStream.Click += (_, _) => QueueClose(QuitStream);

        var quitApp = new Button { Content = "结束主机应用…", Flyout = _confirmExit };
        var confirmation = new StackPanel { Spacing = 12, MaxWidth = 260 };
        confirmation.Children.Add(new TextBlock
        {
            Text = "将断开串流并关闭主机上正在运行的应用，未保存的进度可能丢失。",
            TextWrapping = TextWrapping.Wrap,
        });
        var confirm = new Button { Content = "确认结束应用" };
        confirmation.Children.Add(confirm);
        _confirmExit.Content = confirmation;
        confirm.Click += (_, _) =>
        {
            if (!_shown || _closing || _closed) { return; }
            _confirmExit.Hide();
            SafeClose();
            QuitStreamAndExit?.Invoke();
        };

        var exitButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        exitButtons.Children.Add(quitStream);
        exitButtons.Children.Add(quitApp);
        var editButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        editButtons.Children.Add(apply);
        editButtons.Children.Add(close);
        buttons.Children.Add(exitButtons);
        buttons.Children.Add(editButtons);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 510;
            Grid.SetColumnSpan(left, narrow ? 2 : 1);
            Grid.SetColumn(right, narrow ? 0 : 1);
            Grid.SetColumnSpan(right, narrow ? 2 : 1);
            Grid.SetRow(right, narrow ? 1 : 0);
            buttons.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;
            exitButtons.Orientation = e.NewSize.Width < 290 ? Orientation.Vertical : Orientation.Horizontal;
        };
        Grid.SetRow(buttons, 2);
        Grid.SetColumnSpan(buttons, 2);
        root.Children.Add(buttons);

        _root = root;
        _scale = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = 1, ScaleY = 1, CenterX = 0, CenterY = 0 };
        root.RenderTransform = _scale;
        root.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);

        Content = new ScrollViewer
        {
            Content = root,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        _labels.Apply(root);
        _labels.Apply(confirmation);
        _labels.Status(_bitrateText, _resolutionText, _hostScaleHint);
        Closed += (_, _) => _labels.Clear();
        // 材质跟主窗口/串流窗口一致（设置里选的那种）
        ApplyBackdrop(_settings.BackdropKind);
        StreamSettings.Saved += OnSettingsSaved;
        Closed += (_, _) => StreamSettings.Saved -= OnSettingsSaved;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = false;   // 不要压在其他应用之上，只跟随串流窗口
            presenter.IsResizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }

        ExtendsContentIntoTitleBar = true;
        // 不要 SetTitleBar(root)：那会把整个面板当成标题栏，点哪都在拖窗口，按钮全点不动

        // 去掉窗口边框（DWM 的 1px 白边 + 非客户区）
        try
        {
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            var borderNone = BorderNone;
            var cornerRound = CornerRound;
            DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, ref borderNone, sizeof(int));
            DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref cornerRound, sizeof(int));

            var ncPolicy = 2;   // DWMNCRP_DISABLED
            DwmSetWindowAttribute(hwnd, 2 /* DWMWA_NCRENDERING_POLICY */, ref ncPolicy, sizeof(int));

            const int GWL_STYLE = -16;
            const long WS_CAPTION = 0x00C00000;
            const long WS_THICKFRAME = 0x00040000;
            const long WS_BORDER = 0x00800000;
            const long WS_DLGFRAME = 0x00400000;

            var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            style &= ~(WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME);
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));

            // SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0020 | 0x0002 | 0x0001);
        }
        catch
        {
        }

        // 点弹窗外（失去焦点）自动关闭
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.CodeActivated ||
                e.WindowActivationState == WindowActivationState.PointerActivated)
            {
                _seenActivated = true;
                return;
            }

            // 第一次 Deactivated 常常是打开时的瞬时状态，忽略；之后的才真正关闭。
            // 这里绝对不能 Close()：窗口一旦销毁，_focusWatch / _anim 两个定时器还在跑，
            // 下一拍就会去碰已销毁的 AppWindow / XAML 元素 —— 那是 UI 线程未处理异常，
            // 直接闪退（而且 Application.UnhandledException 未必能拦到）。统一走 SafeClose()。
            // 只有前台切到"别的进程"才关；全屏串流窗口（本进程）抢前台不算离开
            var fgNow = GetForegroundWindow();
            GetWindowThreadProcessId(fgNow, out var fgPid);
            if (_seenActivated && Environment.TickCount64 - _shownAt > 1200 && fgPid != (uint)Environment.ProcessId)
            {
                QueueClose();
            }
        };

        // 兜底：万一窗口还是被强制销毁，先把两个定时器停掉，防止回调访问已销毁对象
        Closed += (_, _) =>
        {
            _closed = true;
            Diag("Closed");
            try { _focusWatch?.Stop(); } catch { }
            try { _anim?.Stop(); } catch { }
            _animDone = null;
        };
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Opacity = 0.8,
        Foreground = new SolidColorBrush(Colors.White),
    };

    internal static void SelectResolution(ComboBox box, int width, int height)
    {
        foreach (var entry in box.Items)
        {
            if (entry is ComboBoxItem item && item.Tag is ValueTuple<int, int> size && size == (width, height))
            {
                box.SelectedItem = item;
                return;
            }
        }

        var current = new ComboBoxItem { Content = $"{width} × {height}", Tag = (width, height) };
        box.Items.Add(current);
        box.SelectedItem = current;
    }

    internal void ShowBitrateStatus(string message)
    {
        if (!_closed && _shown) { _bitrateText.Text = message; }
    }

    internal void ShowResolutionStatus(string message)
    {
        if (!_closed && _shown) { _resolutionText.Text = message; }
    }

    internal void SetPendingResolution((int Width, int Height)? target)
    {
        _pendingResolution = target;
        if (_closed) { return; }
        ShowResolutionStatus(target is { } size ? $"正在切换至 {size.Width} × {size.Height}…" : string.Empty);
        if (target.HasValue) { return; }

        // 更新已确认的基线，不覆盖用户在等待期间改选的下一档。
        _appliedResolution = _resolution.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
            item.Tag is ValueTuple<int, int> size && size == (_settings.Width, _settings.Height));
    }

    private void SyncFromSettings(int? pendingBitrate)
    {
        SelectResolution(_resolution, _settings.Width, _settings.Height);
        _appliedResolution = _resolution.SelectedItem as ComboBoxItem;
        if (_pendingResolution is { } pending) { SelectResolution(_resolution, pending.Width, pending.Height); }

        // 上限必须和设置页一致（1000 Mbps）：以前这里是 200，从控制面板应用任何参数
        // 都会把码率 clamp 成 200 并写回设置，看起来就是"码率老自己变回 200"。
        _bitrate.Value = Math.Clamp((pendingBitrate ?? _settings.BitrateKbps) / 1000.0, 1, 1000);
        _bitrateInput.Value = _bitrate.Value;
        _bitrateText.Text = pendingBitrate.HasValue ? $"正在请求 {_bitrate.Value:F0} Mbps…" : string.Empty;
        _resolutionText.Text = _pendingResolution.HasValue ? "正在切换分辨率…" : string.Empty;
        _fullScreen.IsOn = _settings.FullScreen;
    }

    // 弹窗生命周期诊断：写 popup-diag.log。崩溃时至少能看出最后一步走到哪。
    /// <summary>读取主机当前显示缩放与档位（主机不支持/离线时禁用下拉）。</summary>
    private async Task LoadHostScaleAsync()
    {
        if (string.IsNullOrWhiteSpace(_host) || _hostScale is null || _hostScaleHint is null)
        {
            return;
        }

        var generation = ++_scaleGeneration;
        var port = _settings.HostPort - 5;
        _hostScale.IsEnabled = false;
        _scaleInfo = null;
        _hostScale.Items.Clear();
        if (_hostScaleRing is not null) { _hostScaleRing.IsActive = true; }
        _hostScaleHint.Text = "正在读取主机缩放…";

        // 重开时先等上次写入结束，避免读到写入前的旧值。
        await _scaleWrite;
        if (_closed || generation != _scaleGeneration) { return; }
        DisplayScaleInfo? info = null;
        try { info = await Task.Run(() => HostApi.GetDisplayScale(_host, httpsPort: port)); }
        catch (Exception ex) { Diag($"读取主机缩放失败：{ex.Message}"); }
        if (_closed || generation != _scaleGeneration) { return; }
        if (_hostScaleRing is not null) { _hostScaleRing.IsActive = false; }
        _scaleInfo = info;

        if (info is null)
        {
            _hostScaleHint.Text = "读取失败（主机离线或未配对）";
            return;
        }

        if (!info.IsAvailable)
        {
            var current = info.CurrentScalePercent is int value ? $"{value}%" : "未知";
            _hostScaleHint.Text = $"主机不支持调整缩放（当前 {current}）";
            return;
        }

        _scaleApplying = true;
        foreach (var percent in info.SupportedScalePercents)
        {
            _hostScale.Items.Add(new ComboBoxItem { Content = $"{percent}%", Tag = percent });
        }

        SelectHostScale(info.CurrentScalePercent);
        _scaleApplying = false;

        _hostScale.IsEnabled = true;
        _hostScaleHint.Text = $"当前 {info.CurrentScalePercent ?? 0}% · {info.FriendlyName}";
    }

    private void SelectHostScale(int? value)
    {
        if (_hostScale is null) { return; }
        _hostScale.SelectedItem = _hostScale.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is int percent && percent == value);
    }

    private void HostScale_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_closed || _closing || _scaleApplying || _scaleInfo is null || _hostScale is null || _hostScaleHint is null)
        {
            return;
        }

        if ((_hostScale.SelectedItem as ComboBoxItem)?.Tag is not int percent) { return; }
        if (percent == _scaleInfo.CurrentScalePercent) { return; }

        _scaleWrite = ApplyHostScaleAsync(_scaleInfo, percent, _scaleGeneration);
    }

    private async Task ApplyHostScaleAsync(DisplayScaleInfo info, int percent, int generation)
    {
        if (_hostScale is null || _hostScaleHint is null) { return; }
        var port = _settings.HostPort - 5;
        _scaleApplying = true;
        _hostScale.IsEnabled = false;
        if (_hostScaleRing is not null) { _hostScaleRing.IsActive = true; }
        _hostScaleHint.Text = $"正在设置为 {percent}%…";

        DisplayScaleResult? result = null;
        try { result = await Task.Run(() => HostApi.SetDisplayScale(_host, percent, info.DisplayName, info.DeviceId, port)); }
        catch (Exception ex) { Diag($"设置主机缩放失败：{ex.Message}"); }
        if (_closed || generation != _scaleGeneration) { return; }

        if (_hostScaleRing is not null) { _hostScaleRing.IsActive = false; }
        SelectHostScale(result is { Success: true } ? result.CurrentScalePercent ?? percent : info.CurrentScalePercent);
        _scaleApplying = false;
        _hostScale.IsEnabled = true;

        if (result is null || !result.Success)
        {
            _hostScaleHint.Text = "设置失败：" + (result?.StatusMessage ?? "主机无响应");
            return;
        }

        var now = result.CurrentScalePercent ?? percent;
        _hostScaleHint.Text = result.RestartRequired
            ? $"已接受 {percent}%，主机需重启显示"
            : result.EffectiveImmediately
                ? $"已设置为 {now}%"
                : $"已接受 {percent}%，稍后生效";

        _scaleInfo = info with { CurrentScalePercent = now };
    }

    private static void Diag(string line)
    {
        DiagLog.Write("popup-diag.log", line);
    }

    public bool ShowAt(int x, int y, int width, int height, int? pendingBitrate)
    {
        if (_closed) { return false; }
        if (_shown) { Activate(); return true; }

        Diag($"ShowAt enter hwnd={PanelHwnd} at={x},{y} {width}x{height}");
        SyncFromSettings(pendingBitrate);

        // 上一次的关闭动画可能还没跑完：先停掉。否则它跑完时会把刚打开的窗口再隐藏一遍，
        // 留下"WinUI 认为可见、HWND 实际隐藏"的不一致状态。
        try { _anim?.Stop(); } catch { }
        _animDone = null;
        _closing = false;
        if (_root is not null) { _root.Opacity = 1; }
        if (_scale is not null) { _scale.ScaleX = 1; _scale.ScaleY = 1; }

        // 尺寸由调用方按串流窗口大小算好（物理像素）
        try
        {
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            _shownAt = Environment.TickCount64;
        }
        catch
        {
            try { AppWindow.Hide(); } catch { }
            return false;
        }
        _shown = true;
        _showGeneration++;
        _seenActivated = false;
        Activate();
        if (Content is ScrollViewer scroll) { scroll.ChangeView(null, 0, null, true); }
        SetForegroundWindow(PanelHwnd);   // 确保面板真正成为前台，点别处才能触发关闭

        // 全屏串流窗口是整屏 WS_POPUP，普通 z-order 会被它盖住（表现为"闪一下就消失"）。
        // 面板显示期间置顶，关闭时恢复。
        SetWindowPos(PanelHwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        Diag($"ShowAt t={Environment.TickCount64} fg=0x{GetForegroundWindow().ToInt64():X} self=0x{PanelHwnd.ToInt64():X}");
        Diag($"ShowAt topmost fg=0x{GetForegroundWindow().ToInt64():X} self=0x{PanelHwnd.ToInt64():X}");

        // 每次打开都刷新一次（主机可能在别处改过缩放）
        _ = LoadHostScaleAsync();

        // 失焦关闭：轮询前台窗口，比 Activated 事件可靠（WinUI 有时不派发 Deactivated）
        if (_focusWatch is null)
        {
            _focusWatch = DispatcherQueue.CreateTimer();
            _focusWatch.Interval = TimeSpan.FromMilliseconds(200);
            _focusWatch.IsRepeating = true;
            _focusWatch.Tick += (_, _) =>
            {
                if (_closed)
                {
                    try { _focusWatch?.Stop(); } catch { }
                    return;
                }

                try
                {
                    if (Environment.TickCount64 - _shownAt < 1200)   // 全屏切换/抢前台需要时间，放宽到 1.2s
                    {
                        return;
                    }

                    var self = PanelHwnd;
                    if (self == IntPtr.Zero)
                    {
                        return;
                    }

                    var fg = GetForegroundWindow();
                    if (fg == self || IsChild(self, fg))
                    {
                        return;
                    }

                    // 前台是本进程的其它窗口（典型：全屏串流窗口）也保持打开。
                    // 全屏下 SetForegroundWindow 经常抢不到前台，之前会导致面板刚弹出就被关掉。
                    GetWindowThreadProcessId(fg, out var fgProcess);
                    if (fgProcess == (uint)Environment.ProcessId)
                    {
                        return;
                    }

                    _focusWatch?.Stop();
                    QueueClose();
                }
                catch
                {
                    // 定时器回调里抛异常 = UI 线程闪退，必须吞掉
                }
            };
        }

        _focusWatch.Start();
        AnimateOpen();
        Diag("ShowAt done");
        return true;
    }

    private const int kAnimOpenMs = 160;    // 打开：0.16s
    private const int kAnimCloseMs = 130;   // 关闭：0.13s
    private const int kAnimStepMs = 16;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _anim;
    private long _animStarted;
    private double _animStartOpacity;
    private bool _animIsOpen;
    private Action? _animDone;

    private static double EaseOut(double k) => 1 - (1 - k) * (1 - k);

    private void StartAnim(bool open, Action? done)
    {
        _anim?.Stop();
        if (_root is null) { done?.Invoke(); return; }

        _animIsOpen = open;
        _animDone = done;
        _animStarted = Environment.TickCount64;
        _animStartOpacity = _root.Opacity;

        if (_anim is null)
        {
            _anim = DispatcherQueue.CreateTimer();
            _anim.Interval = TimeSpan.FromMilliseconds(kAnimStepMs);
            _anim.IsRepeating = true;
            _anim.Tick += (_, _) => AnimTick();
        }

        _anim.Start();
    }

    private void AnimTick()
    {
        if (_closed)
        {
            try { _anim?.Stop(); } catch { }
            return;
        }

        try
        {
            if (_anim?.IsRunning != true) { return; }
            var duration = _animIsOpen ? kAnimOpenMs : kAnimCloseMs;
            var k = Math.Min(1.0, (Environment.TickCount64 - _animStarted) / (double)duration);
            double e = EaseOut(k);

            if (_root is not null)
            {
                _root.Opacity = _animIsOpen ? e : _animStartOpacity * (1 - e);
            }

            if (_scale is not null && _animIsOpen)
            {
                var s = 0.94 + 0.06 * e;
                _scale.ScaleX = s;
                _scale.ScaleY = s;
            }

            if (k < 1) { return; }

            _anim?.Stop();
            var done = _animDone;
            _animDone = null;

            if (!_animIsOpen)
            {
                _closing = false;
                // 注意：这里不要再用 AppWindow.Move(-32000,-32000) 把窗口挪出屏幕。
                // 隐藏用 done() 里的 AppWindow.Hide() 就够了；移出屏幕会触发显示器/DPI 变化，
                // 反复开关时很容易把 WinUI 的窗口状态机搞崩（stowed exception），而且会闪一下。
            }

            done?.Invoke();
            Diag($"anim {(_animIsOpen ? "open" : "close")} done");
        }
        catch
        {
            // 定时器回调不能抛：抛出去就是 UI 线程未处理异常 → 闪退
            try { _anim?.Stop(); } catch { }
            var finish = _animDone;
            _animDone = null;
            _closing = false;
            try
            {
                if (_animIsOpen && _root is not null && _scale is not null)
                {
                    _root.Opacity = 1;
                    _scale.ScaleX = _scale.ScaleY = 1;
                }
                else { finish?.Invoke(); }
            }
            catch { }
        }
    }

    private void AnimateOpen()
    {
        if (_root is null || _scale is null) { return; }

        // 起始态：透明 + 略微缩小。
        // 注意：缩放必须动画回 1 —— 之前只给 Opacity 加了动画，ScaleX/ScaleY 停在 0.94，
        // 内容比窗口小 6%，四周露出一圈窗口底色（纯黑），就是"弹窗黑边"。
        _root.Opacity = 0;
        _scale.ScaleX = 0.94;
        _scale.ScaleY = 0.94;

        try
        {
            StartAnim(true, null);
        }
        catch
        {
            // 动画起不来也要保证最终态是对的（否则又会露出黑边）
            _root.Opacity = 1;
            _scale.ScaleX = 1;
            _scale.ScaleY = 1;
        }
    }

    private void AnimateCloseThenDone(Action done)
    {
        // 关闭动画统一走 StartAnim（DispatcherQueueTimer）。
        // 不要用 Storyboard：窗口隐藏后它的 Completed 可能永远不触发；而原来那句
        // "兜底 TryEnqueue(done)" 又会立刻触发隐藏，导致 Completed 在下次打开后才跑到，
        // 把刚显示的窗口再隐藏一遍（WinUI 认为可见 / HWND 实际隐藏，后续操作就危险了）。
        StartAnim(false, done);
    }

    /// <summary>关一次就够，重复调用不会抛。</summary>
    /// <summary>按设置里的材质切换（0=Mica 1=Mica Alt 2=Acrylic 3=无）。</summary>
    private void ApplyBackdrop(int kind)
    {
        switch (kind)
        {
            case 0:
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                if (_root is not null) { _root.Background = null; }
                break;
            case 1:
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                if (_root is not null) { _root.Background = null; }
                break;
            case 2:
                SystemBackdrop = new DesktopAcrylicBackdrop();
                if (_root is not null) { _root.Background = null; }
                break;
            default:
                SystemBackdrop = null;
                if (_root is not null)
                {
                    _root.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 32, 32, 32));
                }
                break;
        }
    }

    private void OnSettingsSaved(StreamSettings saved)
    {
        if (saved.BackdropKind == _settings.BackdropKind)
        {
            return;
        }

        _settings.BackdropKind = saved.BackdropKind;
        ApplyBackdrop(saved.BackdropKind);
    }

    private void QueueClose(Action? afterClose = null)
    {
        var generation = _showGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !_shown || generation != _showGeneration) { return; }
            SafeClose();
            afterClose?.Invoke();
        });
    }

    private void SafeClose()
    {
        if (_closed || !_shown || _closing) { return; }
        _shown = false;
        _closing = true;
        try { _confirmExit.Hide(); } catch { }
        try { SetWindowPos(PanelHwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate); } catch { }
        _scaleGeneration++;
        Diag("SafeClose");
        try { _focusWatch?.Stop(); } catch { }
        try { BeforeClose?.Invoke(); } catch { }
        try { AnimateCloseThenDone(() => { try { AppWindow.Hide(); } catch { } _closing = false; }); } catch { try { AppWindow.Hide(); } catch { } _closing = false; }
    }

    /// <summary>面板窗口的 HWND（给原生窗口做实时跟随）。窗口已销毁时返回 0。</summary>
    public IntPtr PanelHwnd
    {
        get
        {
            try
            {
                return Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }
    }

    /// <summary>只移动/缩放，不激活（弹窗跟随串流窗口用）。</summary>
    public void Reposition(int x, int y, int width, int height)
        => AppWindow.MoveAndResize(new RectInt32(x, y, width, height));

    private void ApplyAndKeepOpen()
    {
        var selectedResolution = _resolution.SelectedItem as ComboBoxItem;
        (int Width, int Height)? resolution = null;
        if ((_pendingResolution.HasValue || selectedResolution != _appliedResolution) &&
            selectedResolution?.Tag is ValueTuple<int, int> size)
        {
            // Tag=(0,0) 表示「本机分辨率」，应用时取主屏物理像素。
            resolution = size == (0, 0) ? ScreenInfo.PrimaryPixels() : size;
        }

        var bitrate = (int)Math.Round(_bitrate.Value) * 1000;
        _apply(resolution, bitrate, _fullScreen.IsOn);
    }
}
