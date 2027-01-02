using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MoonlightWinUI;

/// <summary>
/// 串流预设界面：设置页顶行的保存与管理入口、应用页每台电脑的预设选择器。
/// 预设管理只读写预设存储与 HostEntry.StreamPresetId；不写 _settings，也不触碰正在进行的串流。
/// </summary>
public sealed partial class MainWindow
{
    // LoadSafe 读取失败时不抛异常、Items 为空且拒绝写入；窗口仍可用「全局默认」，原预设文件不被覆盖。
    private readonly StreamPresetStore _presetStore = StreamPresetStore.LoadSafe();
    private HostEntry? _hostPresetTarget;
    private bool _hostPresetPickerSyncing;
    private readonly SolidColorBrush _presetErrorBrush = new(Color.FromArgb(0xFF, 0xFF, 0xB4, 0xAB));
    private readonly SolidColorBrush _presetRowBrush = new(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));

    private void PresetBar_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshPresetBar();
    }

    /// <summary>设置页顶部提示与保存按钮状态；保存按钮在预设文件不可写/损坏时禁用，管理等入口仍可查看原因。</summary>
    private void RefreshPresetBar(string? notice = null)
    {
        var loadError = _presetStore.LoadError;
        var canSave = loadError is null;
        if (SavePresetButton is not null) SavePresetButton.IsEnabled = canSave;
        if (HostSavePresetButton is not null) HostSavePresetButton.IsEnabled = canSave;

        if (!canSave)
        {
            SetPresetBarHint("预设暂不可用：" + loadError);
            return;
        }

        var count = _presetStore.Items.Count;
        if (!string.IsNullOrWhiteSpace(notice))
        {
            SetPresetBarHint(notice);
            return;
        }

        SetPresetBarHint(count == 0
            ? "暂无预设：保存当前全局设置后，可在电脑应用页分别选用"
            : $"{count} 个预设：可在各电脑的应用页分别选用");
    }

    private void SetPresetBarHint(string text)
    {
        if (PresetBarHint is null) return;
        PresetBarHint.Text = text;
        ToolTipService.SetToolTip(PresetBarHint, Locale.T(text));   // 单行省略时悬停可看完整原因
    }

    /// <summary>管理操作/新建预设后即时刷新顶部提示与下拉选项，保留当前电脑的选择。</summary>
    private void RefreshPresetUi(string? notice = null)
    {
        RebuildHostPresetPicker();
        RefreshPresetBar(notice);
    }

    /// <summary>
    /// 由应用页生命周期调用：传入保存的 HostEntry 本体；离开/初始化传 null。
    /// 重建选项时屏蔽 SelectionChanged，避免把程序性选中写回电脑记录。
    /// </summary>
    private void RefreshHostPresetPicker(HostEntry? host)
    {
        _hostPresetTarget = host;
        RefreshPresetUi();
    }

    private void RebuildHostPresetPicker()
    {
        if (HostPresetPicker is null) return;

        _hostPresetPickerSyncing = true;
        try
        {
            HostPresetPicker.Items.Clear();
            var defaultItem = new ComboBoxItem();
            LanguageBindings.SetOption(defaultItem, "全局默认");
            ToolTipService.SetToolTip(defaultItem, Locale.T(BuildGlobalPresetToolTip()));
            HostPresetPicker.Items.Add(defaultItem);

            foreach (var preset in _presetStore.Items)
            {
                var item = new ComboBoxItem { Content = preset.Name, Tag = preset.Id };
                ToolTipService.SetToolTip(item, Locale.T("预设") + ": " + preset.Name + "\n" + LocalSummary(preset));
                HostPresetPicker.Items.Add(item);
            }

            // 没有预设时仍保留并启用「全局默认」；只有尚未绑定电脑时才禁用选择器。
            HostPresetPicker.IsEnabled = _hostPresetTarget is not null;
            var selectedId = _hostPresetTarget is { } host ? _presetStore.Find(host.StreamPresetId)?.Id : null;
            var selectedIndex = 0;
            if (selectedId is not null)
            {
                for (var i = 1; i < HostPresetPicker.Items.Count; i++)
                {
                    if (HostPresetPicker.Items[i] is ComboBoxItem { Tag: string id } &&
                        string.Equals(id, selectedId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIndex = i;
                        break;
                    }
                }
            }
            HostPresetPicker.SelectedIndex = selectedIndex;
        }
        finally
        {
            _hostPresetPickerSyncing = false;
        }

        UpdateHostPresetToolTip();
    }

    private static string LocalSummary(StreamPreset preset) => preset.Summary
        .Replace("自动编码", Locale.T("自动")).Replace("全屏", Locale.T("全屏")).Replace("窗口", Locale.T("窗口"));

    private string BuildGlobalPresetToolTip()
    {
        var tip = $"全局默认：使用设置页的全局串流设置（{_settings}）";
        if (_presetStore.LoadError is { } loadError)
        {
            tip += "\n预设暂不可用：" + loadError;
        }
        else if (_presetStore.Items.Count == 0)
        {
            tip += "\n暂无预设，可用保存按钮把当前全局设置存为预设。";
        }
        return string.Join("\n", tip.Split('\n').Select(Locale.T));
    }

    private void UpdateHostPresetToolTip()
    {
        if (HostPresetPicker is null) return;

        string tip;
        if (_hostPresetTarget is null)
        {
            tip = "打开一台电脑的应用页后，可为这台电脑选择串流预设。";
        }
        else if (HostPresetPicker.SelectedItem is ComboBoxItem { Tag: string id } &&
                 _presetStore.Find(id) is { } preset)
        {
            tip = $"预设：{preset.Name}\n{LocalSummary(preset)}\n仅用于这台电脑的下次串流，不改动全局设置。";
        }
        else
        {
            tip = BuildGlobalPresetToolTip();
        }

        ToolTipService.SetToolTip(HostPresetPicker, Locale.T(tip));
        AutomationProperties.SetHelpText(HostPresetPicker, tip);
    }

    private void HostPresetPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_hostPresetPickerSyncing) return;
        if (HostPresetPicker.SelectedItem is not ComboBoxItem selected) return;
        if (_hostPresetTarget is not { } host) return;

        var nextId = selected.Tag as string;
        var previousId = host.StreamPresetId;
        if (string.Equals(previousId, nextId, StringComparison.OrdinalIgnoreCase))
        {
            UpdateHostPresetToolTip();
            return;
        }

        host.StreamPresetId = nextId;
        if (!HostStore.Save(_hosts))
        {
            host.StreamPresetId = previousId;
            RebuildHostPresetPicker();
            LogDiag($"串流预设：保存电脑绑定失败，已回滚 host={host.Address}:{host.Port} previous={previousId ?? "全局默认"}");
            _ = ShowErrorAsync("切换预设失败", "无法写入电脑列表，已恢复原来的预设选择。请检查本地数据目录的写入权限和磁盘空间。");
            return;
        }

        UpdateHostPresetToolTip();
        LogDiag($"串流预设：host={host.Address}:{host.Port} 选择={_presetStore.Find(nextId)?.Name ?? "全局默认"}");
    }

    /// <summary>打开「保存为预设」对话框。校验失败留在对话框内提示，成功只新建预设，不改 _settings 或当前串流。</summary>
    private async void SavePresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_presetStore.LoadError is { } loadError)
        {
            await ShowErrorAsync("预设暂不可用", loadError + "\n修复或删除预设文件后重启应用，才能保存预设。");
            return;
        }
        if (RootGrid.XamlRoot is null) return;

        var nameBox = new TextBox
        {
            Header = "预设名称",
            PlaceholderText = "例如：1080p 高帧率",
            Text = string.Empty,
        };
        var errorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _presetErrorBrush,
            Text = string.Empty,
        };
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        panel.Children.Add(new TextBlock
        {
            Text = $"当前全局串流设置：{_settings}",
            FontSize = 12,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "预设只保存串流相关参数，不改动全局设置或正在进行的串流。",
            FontSize = 12,
            Opacity = 0.55,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(nameBox);
        panel.Children.Add(errorText);

        StreamPreset? created = null;
        var dialog = new ContentDialog
        {
            Title = "保存为预设",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        dialog.Opened += (_, _) => nameBox.Focus(FocusState.Programmatic);
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                created = _presetStore.Create(nameBox.Text, _settings);
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                errorText.Text = PresetErrorMessage(ex);
                nameBox.Focus(FocusState.Programmatic);
            }
        };

        await dialog.ShowLocalizedAsync();
        if (created is null) return;

        RefreshPresetUi($"已保存预设「{created.Name}」，共 {_presetStore.Items.Count} 个");
        LogDiag($"串流预设：已保存「{created.Name}」 id={created.Id} summary={created.Summary}");
    }

    private async void ManagePresetsButton_Click(object sender, RoutedEventArgs e)
    {
        await ShowPresetManagerAsync();
    }

    /// <summary>管理预设在同一个 ContentDialog 内切换列表/重命名/覆盖确认/删除确认（WinUI 不允许同时弹两个 ContentDialog）。</summary>
    private async Task ShowPresetManagerAsync()
    {
        if (RootGrid.XamlRoot is null) return;

        var body = new StackPanel { Spacing = 12, MinWidth = 320 };
        var dialog = new ContentDialog
        {
            Title = "管理预设",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 460,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
        };

        void AddText(string text, double size = 13, double opacity = 0.8, bool error = false, bool semibold = false)
        {
            var block = new TextBlock
            {
                Text = Locale.T(text),
                FontSize = size,
                Opacity = opacity,
                TextWrapping = TextWrapping.Wrap,
            };
            if (semibold) block.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            if (error) { block.Foreground = _presetErrorBrush; block.Opacity = 1; }
            body.Children.Add(block);
        }

        Button MakeButton(string text, Action onClick)
        {
            var button = new Button { Content = Locale.T(text), FontSize = 12, Padding = new Thickness(10, 4, 10, 4) };
            button.Click += (_, _) => onClick();
            return button;
        }

        StackPanel MakeActions(params (string Text, Action Click)[] actions)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var (text, click) in actions) row.Children.Add(MakeButton(text, click));
            return row;
        }

        void ShowList(string? notice = null, bool isError = false)
        {
            body.Children.Clear();
            if (!string.IsNullOrWhiteSpace(notice)) AddText(notice, size: 12, error: isError);

            var presets = _presetStore.Items;
            if (presets.Count == 0)
            {
                AddText("还没有预设。在设置页顶部点击「保存为预设」，即可把当前全局串流设置保存下来。", size: 12, opacity: 0.7);
                return;
            }

            foreach (var preset in presets)
            {
                var item = preset;
                var panel = new StackPanel { Spacing = 6 };
                panel.Children.Add(new TextBlock
                {
                    Tag = "Literal",
                    Text = item.Name,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                });
                panel.Children.Add(new TextBlock
                {
                    Text = LocalSummary(item),
                    FontSize = 12,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap,
                });
                panel.Children.Add(MakeActions(
                    ("重命名", () => ShowRename(item)),
                    ("用当前设置覆盖", () => ShowOverwrite(item)),
                    ("删除", () => ShowDelete(item))));
                body.Children.Add(new Border
                {
                    Background = _presetRowBrush,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 10, 12, 10),
                    Child = panel,
                });
            }
        }

        void ShowRename(StreamPreset preset)
        {
            body.Children.Clear();
            AddText($"重命名预设「{preset.Name}」", size: 16, opacity: 1, semibold: true);
            AddText(LocalSummary(preset), size: 12, opacity: 0.65);
            var box = new TextBox { Header = Locale.T("新名称"), Text = preset.Name };
            body.Children.Add(box);
            var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = _presetErrorBrush };
            body.Children.Add(error);
            body.Children.Add(MakeActions(
                ("保存名称", () =>
                {
                    try
                    {
                        _presetStore.Rename(preset.Id, box.Text);
                        var name = _presetStore.Find(preset.Id)?.Name ?? box.Text.Trim();
                        RefreshPresetUi();
                        ShowList($"已重命名为「{name}」。");
                    }
                    catch (Exception ex)
                    {
                        error.Text = PresetErrorMessage(ex);
                        box.Focus(FocusState.Programmatic);
                    }
                }),
                ("取消", () => ShowList())));
            box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        }

        void ShowOverwrite(StreamPreset preset)
        {
            body.Children.Clear();
            AddText($"用当前设置覆盖「{preset.Name}」？", size: 16, opacity: 1, semibold: true);
            AddText($"将保存当前全局串流设置：{_settings}\n原摘要：{LocalSummary(preset)}", size: 12, opacity: 0.75);
            AddText("覆盖后保留预设名称；已绑定此预设的电脑下次串流时使用新设置，不会修改全局设置或正在进行的串流。", size: 12, opacity: 0.55);
            body.Children.Add(MakeActions(
                ("确认覆盖", () =>
                {
                    try
                    {
                        _presetStore.Update(preset.Id, _settings);
                        var updated = _presetStore.Find(preset.Id);
                        RefreshPresetUi();
                        ShowList(updated is null
                            ? $"已用当前设置覆盖「{preset.Name}」。"
                            : $"已用当前设置覆盖「{preset.Name}」：{updated.Summary}");
                    }
                    catch (Exception ex)
                    {
                        ShowList("覆盖失败：" + PresetErrorMessage(ex), isError: true);
                    }
                }),
                ("取消", () => ShowList())));
        }

        void ShowDelete(StreamPreset preset)
        {
            body.Children.Clear();
            AddText($"删除预设「{preset.Name}」？", size: 16, opacity: 1, semibold: true);
            AddText($"删除后无法恢复。已绑定此预设的电脑会清除绑定并回退到「全局默认」。\n{LocalSummary(preset)}", size: 12, opacity: 0.75);
            body.Children.Add(MakeActions(
                ("确认删除", () =>
                {
                    try
                    {
                        _presetStore.Delete(preset.Id);
                    }
                    catch (Exception ex)
                    {
                        ShowList("删除失败：" + PresetErrorMessage(ex), isError: true);
                        return;
                    }

                    var clearNotice = ClearDeletedPresetReferences(preset.Id);
                    RefreshPresetUi();
                    ShowList($"已删除预设「{preset.Name}」。" + clearNotice);
                }),
                ("取消", () => ShowList())));
        }

        RenderManagerBody();

        void RenderManagerBody()
        {
            body.Children.Clear();
            if (_presetStore.LoadError is { } loadError)
            {
                // 不显示会误导的正常空列表：直接说明原文件未覆盖，以及当前仍可使用全局默认。
                AddText(loadError, size: 13, error: true);
                AddText("修复或删除预设文件后重启应用。当前所有电脑仍可使用「全局默认」，不会使用到损坏的预设。", size: 12, opacity: 0.65);
                return;
            }
            ShowList();
        }

        await dialog.ShowLocalizedAsync();
    }

    /// <summary>删除预设后清除所有电脑对它的绑定并保存 hosts.json；写盘失败则恢复原引用并说明回退行为。</summary>
    private string? ClearDeletedPresetReferences(string presetId)
    {
        var affected = _hosts.Where(h => PresetIdEquals(h.StreamPresetId, presetId)).ToList();
        if (affected.Count == 0) return null;

        var previous = affected.Select(h => (Host: h, Id: h.StreamPresetId)).ToList();
        foreach (var host in affected) host.StreamPresetId = null;

        bool saved;
        try
        {
            saved = HostStore.Save(_hosts);
        }
        catch (Exception ex)
        {
            saved = false;
            LogDiag($"串流预设：清除绑定保存异常 {ex.GetType().Name}: {ex.Message}");
        }

        if (saved)
        {
            LogDiag($"串流预设：删除 {presetId} 后已清除 {affected.Count} 台电脑的绑定并回退全局默认");
            return affected.Count == 1 ? "1 台电脑已回退到全局默认。" : $"{affected.Count} 台电脑已回退到全局默认。";
        }

        foreach (var item in previous) item.Host.StreamPresetId = item.Id;
        LogDiag($"串流预设：删除 {presetId} 后清除 {affected.Count} 台电脑的绑定失败，保留原引用（启动时回退全局默认）");
        return $"但未能保存电脑列表（hosts.json），这 {affected.Count} 台电脑的原绑定已保留；它们下次串流会按全局默认处理。";
    }

    private static bool PresetIdEquals(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        if (Guid.TryParse(left, out var a) && Guid.TryParse(right, out var b)) return a == b;
        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>去掉 ArgumentException.Message 追加的英文参数名后缀，只向用户展示中文原因。</summary>
    private static string PresetErrorMessage(Exception ex)
    {
        var message = ex.Message;
        const string parameterSuffix = " (Parameter '";
        var index = message.IndexOf(parameterSuffix, StringComparison.Ordinal);
        if (index > 0) message = message[..index];
        return Locale.T(string.IsNullOrWhiteSpace(message) ? "操作失败，请稍后重试。" : message);
    }
}
