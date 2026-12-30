using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace MoonlightWinUI;

/// <summary>只重排已配对电脑卡片；不传主机数据，不影响发现项、应用卡片和原有点击手势。</summary>
public sealed partial class MainWindow
{
    private const string HostDragFormat = "MoonlightHostCardOrder";
    private Grid? _hostDragSource;
    private Border? _hostDropFrame;

    private void InitHostReorder()
    {
        DeviceList.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); // 缝隙也可命中。
        DeviceList.AllowDrop = true;
        DeviceList.DragEnter += DeviceList_DragOver;
        DeviceList.DragOver += DeviceList_DragOver;
        DeviceList.Drop += DeviceList_Drop;
        DeviceList.DragLeave += DeviceList_DragLeave;
    }

    private void EnableHostReorder(FrameworkElement slot)
    {
        slot.CanDrag = true;
        slot.DragStarting += DeviceCard_DragStarting;
        slot.DropCompleted += DeviceCard_DropCompleted;
    }

    private void DeviceCard_DragStarting(UIElement sender, DragStartingEventArgs e)
    {
        if (sender is not Grid source || !IsPairedHostSlot(source))
        {
            e.Cancel = true;
            return;
        }
        e.AllowedOperations = DataPackageOperation.Move;
        e.Data.RequestedOperation = DataPackageOperation.Move;
        e.Data.SetData(HostDragFormat, "1"); // 仅作拖动标记，不含地址、凭据或对象引用。
        ClearHostDrag();
        _hostDragSource = source;
    }

    private void DeviceCard_DropCompleted(UIElement sender, DropCompletedEventArgs e)
    {
        if (ReferenceEquals(sender, _hostDragSource))
        {
            ClearHostDrag();
        }
    }

    private bool IsPairedHostSlot(FrameworkElement slot)
    {
        for (var i = 0; i < _hosts.Count && i < DeviceList.Items.Count; i++)
        {
            if (ReferenceEquals(DeviceList.Items[i], slot) && ReferenceEquals(slot.Tag, _hosts[i]))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsHostDrag(DragEventArgs e) =>
        _hostDragSource is { } source && IsPairedHostSlot(source) && HostPage.Visibility != Visibility.Visible &&
        ComputersPage.Visibility == Visibility.Visible && e.DataView.Contains(HostDragFormat) &&
        e.AllowedOperations.HasFlag(DataPackageOperation.Move);

    private void DeviceList_DragOver(object sender, DragEventArgs e)
    {
        if (!IsHostDrag(e))
        {
            return;
        }
        var target = LocateHostDrop(e.GetPosition(DeviceList));
        ApplyHostDropFrame(target >= 0 ? (Grid)DeviceList.Items[target] : null);
        e.AcceptedOperation = target >= 0 ? DataPackageOperation.Move : DataPackageOperation.None;
        e.Handled = true;
    }

    private void DeviceList_Drop(object sender, DragEventArgs e)
    {
        if (!IsHostDrag(e))
        {
            return;
        }
        var source = _hostDragSource!;
        var from = DeviceList.Items.IndexOf(source);
        var target = LocateHostDrop(e.GetPosition(DeviceList));
        RemoveHostDropFrame(); // 先从目标 Grid 移走插入线，再改列表或重建。
        ClearHostDrag();
        e.AcceptedOperation = DataPackageOperation.None;
        e.Handled = true;
        if (target < 0 || target == from)
        {
            return;
        }

        var saved = false;
        try
        {
            // 候选顺序由 TryMove 同步保存；失败不更改内存和界面。
            saved = HostCardOrder.TryMove(_hosts, from, target, HostStore.Save);
            if (!saved)
            {
                _ = ShowErrorAsync("调整顺序失败", "无法保存新的电脑顺序，已保留原来的排列。请检查本地数据目录的写入权限和磁盘空间后重试。");
                return;
            }
            var sourceIndex = DeviceList.Items.IndexOf(source);
            if (sourceIndex < 0)
            {
                BuildDeviceCards();
                return;
            }
            // 复用原已配对卡片及状态：这里 from/target 覆盖所有已配对项，source 新序下标即 target。
            DeviceList.Items.RemoveAt(sourceIndex);
            DeviceList.Items.Insert(target, source);
            e.AcceptedOperation = DataPackageOperation.Move;
        }
        catch (Exception ex)
        {
            LogDiag($"电脑排序：保存或更新列表失败：{ex.Message}");
            if (!saved)
            {
                _ = ShowErrorAsync("调整顺序失败", "无法保存新的电脑顺序，已保留原来的排列。请检查本地数据目录的写入权限和磁盘空间后重试。");
            }
            BuildDeviceCards();
        }
    }

    private void DeviceList_DragLeave(object sender, DragEventArgs e)
    {
        if (IsHostDrag(e))
        {
            RemoveHostDropFrame();
        }
    }

    private int LocateHostDrop(Windows.Foundation.Point point)
    {
        if (!IsHostDragPoint(point))
        {
            return -1;
        }

        var centers = new List<(double X, double Y)>(_hosts.Count);
        var target = -1;
        for (var i = 0; i < _hosts.Count && i < DeviceList.Items.Count; i++)
        {
            if (DeviceList.Items[i] is not Grid slot || slot.Tag is not HostEntry host || !ReferenceEquals(host, _hosts[i]))
            {
                return -1; // 已配对前缀不符合内存序：拒绝越界或未配对卡片参与排序。
            }
            Windows.Foundation.Point origin;
            try { origin = slot.TransformToVisual(DeviceList).TransformPoint(new(0, 0)); }
            catch { return -1; }
            var halfW = slot.ActualWidth / 2;
            var halfH = slot.ActualHeight / 2;
            centers.Add((origin.X + halfW, origin.Y + halfH));
            if (target < 0 && point.X >= origin.X - 5 && point.X <= origin.X + slot.ActualWidth + 5 &&
                point.Y >= origin.Y - 5 && point.Y <= origin.Y + slot.ActualHeight + 5)
            {
                target = i;
            }
        }
        if (target < 0)
        {
            return -1;
        }
        var index = HostCardOrder.Nearest(point.X, point.Y, centers);
        if (index < 0 || index >= centers.Count || ReferenceEquals(DeviceList.Items[index], _hostDragSource))
        {
            return -1;
        }
        return index;
    }

    private bool IsHostDragPoint(Windows.Foundation.Point point) =>
        _hostDragSource is not null && point.X >= 0 && point.Y >= 0 &&
        point.X < DeviceList.ActualWidth && point.Y < DeviceList.ActualHeight;

    private void ApplyHostDropFrame(Grid? destination)
    {
        if (destination is null)
        {
            RemoveHostDropFrame();
            return;
        }
        if (ReferenceEquals(_hostDropFrame?.Parent, destination))
        {
            return;
        }
        RemoveHostDropFrame();
        // 目标卡片是最近中心对应的已配对卡片（矩形±5内），不是随意经过的未配对卡片。
        _hostDropFrame = new Border
        {
            Margin = new Thickness(5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            BorderBrush = Application.Current.Resources["AccentTextFillColorPrimaryBrush"] as SolidColorBrush
                ?? new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue),
            IsHitTestVisible = false,
        };
        destination.Children.Add(_hostDropFrame);
    }

    private void RemoveHostDropFrame()
    {
        if (_hostDropFrame?.Parent is Panel owner)
        {
            owner.Children.Remove(_hostDropFrame);
        }
        _hostDropFrame = null;
    }

    private void ClearHostDrag()
    {
        RemoveHostDropFrame();
        _hostDragSource = null;
    }
}
