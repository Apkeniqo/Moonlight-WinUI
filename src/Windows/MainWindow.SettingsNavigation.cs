using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MoonlightWinUI;

/// <summary>
/// 设置页右侧短横线导航：7 个原生 Button（命中区固定）+ 标题布局 Y 缓存。
/// 线条全部右对齐向左延伸；当前条固定居中行（第 6 行），其余条按分类索引上下排开、不循环。
/// 逐帧只读缓存并更新当前项，不 Measure、不写滚动状态。
/// </summary>
public sealed partial class MainWindow
{
    private const int SettingsNavCount = 7;
    private const int SettingsNavCenterRow = 6;      // 13 个等高行里的中间行：当前条永远在这里
    private const float SettingsNavHoverScale = 1.2f;
    private const double SettingsNavRailHoverOpacity = 1.0;    // 指针在整条导航区域内：普通条完全显现（当前项仍靠长度/粗细/标签强调）
    private const double SettingsNavNearOpacity = 0.38;        // 区域外：紧邻当前条
    private const double SettingsNavFarOpacity = 0.10;         // 区域外：距当前条最远，仍可见、不消失

    private readonly Button[] _settingsNavButtons = new Button[SettingsNavCount];
    private readonly Border[] _settingsNavLines = new Border[SettingsNavCount];
    private readonly List<TextBlock> _settingsNavTitles = new();
    private readonly double[] _settingsNavY = new double[SettingsNavCount];
    // 所有横线共用一个全不透明主题前景色画刷；明暗只由各横线自己的 Opacity 决定，不再叠乘画刷 alpha。
    private readonly SolidColorBrush _settingsNavBrush = new(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private bool _settingsNavLayoutValid;
    private bool _settingsNavRailHover;
    private int _settingsNavActive = -1;
    private double _settingsNavOffset;

    // InitializeComponent 之后调用一次：在 SettingsCategoryRail（Grid）里追加 7 个透明无边框原生 Button；类别文字取自标题。
    private void InitSettingsNavigation()
    {
        if (_settingsNavButtons[0] is not null) return;

        _settingsNavTitles.AddRange(SettingsPage.Children.OfType<StackPanel>().Take(SettingsNavCount)
            .Select(section => section.Children.FirstOrDefault() as TextBlock).OfType<TextBlock>());
        var transparent = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        for (var i = 0; i < SettingsNavCount; i++)
        {
            var index = i;
            // 真正的线条：右对齐、距右 4 DIP，固定以自身右端中心为缩放原点；缩放只发生在这里，Button 命中区不缩放。
            var line = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0), IsHitTestVisible = false, Scale = Vector3.One,
                ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(120) },
                OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(120) },
            };
            // 命中区：宽 44、随所在行垂直拉伸（行高由 XAML 的 13 个等高行决定），整体靠右；线条向左延伸。
            var button = new Button
            {
                Width = 44, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = transparent, BorderBrush = transparent, CornerRadius = new CornerRadius(0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Right, VerticalContentAlignment = VerticalAlignment.Center,
                Content = line, IsTabStop = true, TabIndex = index, UseSystemFocusVisuals = true,   // 原生键盘、焦点与自动化可用
            };
            // 透明无边框且不重写模板：悬停/按下/禁用的 ThemeResource 也覆盖为透明，保留 Button 原生行为。
            foreach (var key in new[] { "ButtonBackground", "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBackgroundDisabled",
                                           "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled" })
                button.Resources[key] = transparent;

            var category = index < _settingsNavTitles.Count ? _settingsNavTitles[index].Text : string.Empty;
            ToolTipService.SetToolTip(button, category);
            AutomationProperties.SetName(button, category);
            AutomationProperties.SetAutomationId(button, $"SettingsNavButton{index}");
            button.Click += SettingsNavigationButton_Click;
            button.PointerEntered += SettingsNavigationButton_PointerEntered;
            button.PointerExited += SettingsNavigationButton_PointerExited;
            _settingsNavButtons[index] = button;
            _settingsNavLines[index] = line;
            SettingsCategoryRail.Children.Add(button);   // 不清空 Rail：保留 XAML 的 SettingsCategoryLabel
        }

        SettingsCategoryRail.Background ??= transparent;   // 整个导轨区域都要能接收 PointerEntered/Exited
        SettingsCategoryRail.PointerEntered += SettingsNavigationRail_PointerEntered;
        SettingsCategoryRail.PointerExited += SettingsNavigationRail_PointerExited;
        SettingsHost.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, SettingsNavigationHost_VisibilityChanged);
        SettingsCategoryRail.ActualThemeChanged += (_, _) => ApplySettingsNavigationTheme();
        ApplySettingsNavigationTheme();
        UpdateSettingsNavigation(0);   // 首次未测量：默认高亮第一项，布局就绪后由 Refresh 修正
        LogDiag($"settings nav init: buttons={SettingsNavCount} titles={_settingsNavTitles.Count} theme={SettingsCategoryRail.ActualTheme}");
    }

    private void RefreshNavigationLanguage()
    {
        for (var i = 0; i < Math.Min(SettingsNavCount, _settingsNavTitles.Count); i++)
        {
            var category = _settingsNavTitles[i].Text;
            ToolTipService.SetToolTip(_settingsNavButtons[i], category);
            AutomationProperties.SetName(_settingsNavButtons[i], category);
        }
        _settingsNavActive = -1;
        UpdateSettingsNavigation(_settingsNavOffset);
        DispatcherQueue.TryEnqueue(RefreshSettingsNavigation);
    }

    // 主题只决定唯一画刷的颜色（深色白、浅色近黑，均全不透明）；当前/普通/悬停的明暗差异全部交给 Opacity。
    private void ApplySettingsNavigationTheme()
    {
        var dark = SettingsCategoryRail.ActualTheme != ElementTheme.Light;
        _settingsNavBrush.Color = dark ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A);
    }

    // 范围刷新（首次显示、调整大小、显隐恢复、内容高度变化）后调用：只读布局，重算相对 SettingsPage 的标题 Y 缓存。
    private void RefreshSettingsNavigation()
    {
        if (_settingsNavButtons[0] is null) return;

        var valid = _settingsNavTitles.Count >= SettingsNavCount && SettingsPage.ActualHeight > 0 && SettingsViewport.ActualHeight > 0;
        var ys = new double[SettingsNavCount];
        if (valid)
        {
            for (var i = 0; i < SettingsNavCount; i++)
            {
                var title = _settingsNavTitles[i];
                if (title.ActualHeight <= 0) { valid = false; break; }
                // 直接用标题相对 SettingsPage 的布局坐标（已是稳定的页内坐标，不再加减 SettingsTranslate）。
                ys[i] = title.TransformToVisual(SettingsPage).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                if (double.IsNaN(ys[i]) || double.IsInfinity(ys[i]) || ys[i] < 0 || (i > 0 && ys[i] <= ys[i - 1])) { valid = false; break; }
            }
        }
        if (valid)
        {
            var changed = !_settingsNavLayoutValid;
            for (var i = 0; i < SettingsNavCount && !changed; i++) changed = Math.Abs(_settingsNavY[i] - ys[i]) > 0.05;
            Array.Copy(ys, _settingsNavY, SettingsNavCount);
            if (changed) LogScrollDiag($"settings nav layout: ys=[{string.Join(", ", Array.ConvertAll(ys, v => v.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}]");
        }
        else if (_settingsNavLayoutValid)
        {
            LogScrollDiag("settings nav layout: invalid（尚未测量或已隐藏），默认高亮第一项");
        }
        _settingsNavLayoutValid = valid;
        UpdateSettingsNavigation(_settingsNavOffset);
    }

    // 逐帧/拖动/跳转调用：只记录偏移并解析当前项；不读布局、不测量；索引未变直接返回，不重复写属性/行位置。
    private void UpdateSettingsNavigation(double offset)
    {
        if (_settingsNavButtons[0] is null) return;

        _settingsNavOffset = double.IsFinite(offset) && offset > 0 ? offset : 0;
        var active = ResolveSettingsNavigationIndex(_settingsNavOffset);
        if (active == _settingsNavActive) return;
        _settingsNavActive = active;

        // 左侧标签显示当前分类名（文本直接来自缓存标题）。
        SettingsCategoryLabel.Text = active < _settingsNavTitles.Count ? _settingsNavTitles[active].Text : string.Empty;
        for (var i = 0; i < SettingsNavCount; i++)
        {
            var isActive = i == active;
            var width = isActive ? 30.0 : i % 3 == 0 ? 20.0 : 16.0;   // 当前 30；普通 16，隔两三条稍长为 20
            var height = isActive ? 3.0 : 2.0;                        // 当前 3；普通 2
            var line = _settingsNavLines[i];
            line.Width = width;
            line.Height = height;
            line.CornerRadius = new CornerRadius(height / 2);         // 圆头短横线
            // UIElement.CenterPoint 用元素局部 DIP：取右端中心，Scale 时右端固定、线条向左放大。
            line.CenterPoint = new Vector3((float)width, (float)height / 2, 0);
            line.Background = _settingsNavBrush;
            // 当前条始终落在中间行；active=0 时占第 6~12 行，active=6 时占第 0~6 行，首尾都居中、不环绕。
            Grid.SetRow(_settingsNavButtons[i], SettingsNavCenterRow + i - active);
        }
        ApplySettingsNavigationOpacities();
    }

    // 非当前条：导轨外随距离渐淡（0.38 → 0.10，不消失）；指针在导轨区域内全部恢复到 1.0（完全显现）；当前条始终 1。
    private void ApplySettingsNavigationOpacities()
    {
        for (var i = 0; i < SettingsNavCount; i++)
        {
            var line = _settingsNavLines[i];
            if (i == _settingsNavActive) line.Opacity = 1.0;
            else if (_settingsNavRailHover) line.Opacity = SettingsNavRailHoverOpacity;
            else line.Opacity = Math.Max(SettingsNavFarOpacity, SettingsNavNearOpacity - (Math.Abs(i - _settingsNavActive) - 1) * 0.056);
        }
    }

    // 整个导轨区域的悬停状态：只恢复横线清晰度，不改变当前项、不触发滚动。
    private void SettingsNavigationRail_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_settingsNavRailHover) return;
        _settingsNavRailHover = true;
        ApplySettingsNavigationOpacities();
    }
    private void SettingsNavigationRail_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        ResetSettingsNavigationHover();
    }
    // 指针离开导轨、或设置页隐藏/切页时清掉区域悬停与单条缩放，避免再次显示后残留悬停（全显现）或 1.2 倍状态。
    private void ResetSettingsNavigationHover()
    {
        if (_settingsNavButtons[0] is null) return;
        _settingsNavRailHover = false;
        for (var i = 0; i < SettingsNavCount; i++)
        {
            var line = _settingsNavLines[i];
            if (line.Scale != Vector3.One) line.Scale = Vector3.One;
        }
        ApplySettingsNavigationOpacities();
    }
    private void SettingsNavigationHost_VisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        ResetSettingsNavigationHover();
    }

    // 单条悬停：只改内部线条的 Scale（ScaleTransition 120ms 隐式动画自动重定向，无并行动画）；Button 命中区保持 44×行高。
    private void SettingsNavigationButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button) SetSettingsNavigationLineScale(button, SettingsNavHoverScale);
    }
    private void SettingsNavigationButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button) SetSettingsNavigationLineScale(button, 1f);
    }
    private void SetSettingsNavigationLineScale(Button button, float scale)
    {
        var index = Array.IndexOf(_settingsNavButtons, button);
        if (index < 0) return;
        var target = new Vector3(scale, scale, 1f);
        var line = _settingsNavLines[index];
        if (line.Scale == target) return;
        line.Scale = target;
    }

    // 最后分类标题的布局 Y（绝对内容偏移，DIP，未 clamp），供 SettingsScrollMax 作 max 下限；只读缓存，不测量/不刷新/不写滚动状态。
    private double SettingsLastSectionOffset() => _settingsNavLayoutValid ? _settingsNavY[SettingsNavCount - 1] : 0;

    // 未测量/无滚动范围默认第一项；有滚动且到底才高亮最后一项；否则取最后一个 Y <= offset+1 的分类。
    private int ResolveSettingsNavigationIndex(double offset)
    {
        if (!_settingsNavLayoutValid) return 0;
        var max = SettingsScrollMax();
        if (!double.IsFinite(max) || max <= 0.5) return 0;
        if (offset >= max - 0.5) return SettingsNavCount - 1;
        var active = 0;
        for (var i = 1; i < SettingsNavCount; i++)
        {
            if (offset + 1.0 < _settingsNavY[i]) break;
            active = i;
        }
        return active;
    }

    // 点击：传该分类标题的绝对内容偏移；clamp、动画与滚动状态全部由 JumpToSettingsSection 负责。
    private void SettingsNavigationButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var index = Array.IndexOf(_settingsNavButtons, button);
        if (index < 0) return;
        if (!_settingsNavLayoutValid) RefreshSettingsNavigation();
        if (_settingsNavLayoutValid) JumpToSettingsSection(_settingsNavY[index]);
    }
}
