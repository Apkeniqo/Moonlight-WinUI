using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using static MoonlightWinUI.Locale;

namespace MoonlightWinUI;

// Each window owns its bindings. Only authored labels are captured, before user data is populated.
internal sealed class LanguageBindings
{
    private readonly List<Action> _updates = new();
    public void Refresh()
    {
        foreach (var update in _updates) update();
    }
    private readonly List<Action> _detach = new();
    public void Clear()
    {
        foreach (var detach in _detach) detach();
        _detach.Clear();
        _updates.Clear();
        _watched.Clear();
    }
    public void Bind(string source, Action<string> write)
    {
        void Render() => write(T(source));
        _updates.Add(Render);
        Render();
    }
    private readonly HashSet<(DependencyObject, DependencyProperty)> _watched = new();
    public void Watch(DependencyObject element, DependencyProperty property)
    {
        if (!_watched.Add((element, property))) return;
        string? original = element.GetValue(property) as string;
        bool applying = false;
        void Render()
        {
            if (original == null) return;
            var translated = T(original);
            if (element.GetValue(property) as string == translated) return;
            applying = true;
            try { element.SetValue(property, translated); }
            finally { applying = false; }
        }
        var token = element.RegisterPropertyChangedCallback(property, (obj, key) =>
        {
            if (applying) return;
            original = obj.GetValue(key) as string;
            Render();
        });
        _detach.Add(() => element.UnregisterPropertyChangedCallback(property, token));
        _updates.Add(Render);
        Render();
    }
    public void Status(params TextBlock[] fields)
    {
        foreach (var field in fields) Watch(field, TextBlock.TextProperty);
    }
    public static LanguageOption SetOption(ComboBoxItem item, string source)
    {
        var option = new LanguageOption(source);
        item.ContentTemplate = (DataTemplate)Application.Current.Resources["LanguageOptionTemplate"];
        item.Content = option;
        return option;
    }
    public void Apply(object? obj)
    {
        if (obj is not FrameworkElement e) return;
        if (ToolTipService.GetToolTip(e) is string tip) Bind(tip, value => ToolTipService.SetToolTip(e, value));
        var name = AutomationProperties.GetName(e);
        if (!string.IsNullOrEmpty(name)) Bind(name, value => AutomationProperties.SetName(e, value));
        switch (e)
        {
            case Panel p: foreach (var child in p.Children) Apply(child); break;
            case Border b: Apply(b.Child); break;
            case ScrollViewer scroll: Apply(scroll.Content); break;
            case Viewbox view: Apply(view.Child); break;
            case NavigationView n:
                foreach (var item in n.MenuItems) Apply(item);
                foreach (var item in n.FooterMenuItems) Apply(item);
                Apply(n.Content); break;
            case TextBlock label:
                if (label.Tag is not "Literal" && (!string.IsNullOrEmpty(label.Text) || label.Tag is "LocalizedStatus"))
                {
                    if (label.Name?.StartsWith("Perf", StringComparison.Ordinal) == true) label.Text = T(label.Text);
                    else Status(label);
                    if (label.Width == 110) label.TextWrapping = TextWrapping.Wrap;
                }
                break;
            case ToggleSwitch toggle:
                if (toggle.Header is string h) Bind(h, value => toggle.Header = value);
                if (toggle.OnContent is string on) Bind(on, value => toggle.OnContent = value);
                if (toggle.OffContent is string off) Bind(off, value => toggle.OffContent = off == "关闭" && Column != 0 ? T("关") : value);
                break;
            case TextBox box:
                if (box.Header is string header) Bind(header, value => box.Header = value);
                if (!string.IsNullOrEmpty(box.PlaceholderText)) Bind(box.PlaceholderText, value => box.PlaceholderText = value);
                break;
            case NumberBox number:
                if (number.Header is string nh) Bind(nh, value => number.Header = value);
                break;
            case ComboBox combo:
                if (!string.IsNullOrEmpty(combo.PlaceholderText)) Bind(combo.PlaceholderText, value => combo.PlaceholderText = value);
                if (combo.ItemsSource == null) foreach (var item in combo.Items) Apply(item);
                break;
            case ComboBoxItem { Content: string source } item:
                if (source.Any(c => c >= '一' && c <= '鿿'))
                    _updates.Add(SetOption(item, source).Refresh);
                break;
            case ContentControl c:
                if (c.Content is string) Watch(c, ContentControl.ContentProperty);
                else Apply(c.Content);
                break;
        }
    }
}

internal static class LocalizedUi
{
    internal static void Menu(MenuFlyout flyout)
    {
        foreach (var item in flyout.Items.OfType<MenuFlyoutItem>()) item.Text = T(item.Text);
    }
    internal static IAsyncOperation<ContentDialogResult> ShowLocalizedAsync(this ContentDialog dialog)
    {
        var labels = new LanguageBindings();
        labels.Watch(dialog, ContentDialog.TitleProperty);
        labels.Watch(dialog, ContentDialog.PrimaryButtonTextProperty);
        labels.Watch(dialog, ContentDialog.SecondaryButtonTextProperty);
        labels.Watch(dialog, ContentDialog.CloseButtonTextProperty);
        if (dialog.Content is string) labels.Watch(dialog, ContentControl.ContentProperty);
        else labels.Apply(dialog.Content);
        void Refresh() => labels.Refresh();
        void Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
        {
            LanguageChanged -= Refresh;
            sender.Closed -= Closed;
            labels.Clear();
        }
        LanguageChanged += Refresh;
        dialog.Closed += Closed;
        try { return dialog.ShowAsync(); }
        catch { LanguageChanged -= Refresh; dialog.Closed -= Closed; labels.Clear(); throw; }
    }
    internal static event Action? LanguageChanged;
    internal static void Refresh() => LanguageChanged?.Invoke();
}
