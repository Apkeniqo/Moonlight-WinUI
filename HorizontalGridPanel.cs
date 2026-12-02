using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace MoonlightWinUI;

/// <summary>
/// 横向滚动、固定行数（默认 2 行）的网格面板：列优先填充，再向右开下一列。
///
/// 槽位尺寸由外部通过 ItemWidth/ItemHeight/ColumnSpacing/RowSpacingRatio 注入，
/// 不从子元素 DesiredSize 反推 —— DesiredSize 含 Margin、首帧还是 0、标题文本高度会抖。
/// </summary>
public sealed class HorizontalGridPanel : Panel
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(
        nameof(Rows), typeof(int), typeof(HorizontalGridPanel),
        new PropertyMetadata(2, OnLayoutChanged));

    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(HorizontalGridPanel),
        new PropertyMetadata(0d, OnLayoutChanged));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(HorizontalGridPanel),
        new PropertyMetadata(0d, OnLayoutChanged));

    public static readonly DependencyProperty ColumnSpacingProperty = DependencyProperty.Register(
        nameof(ColumnSpacing), typeof(double), typeof(HorizontalGridPanel),
        new PropertyMetadata(0d, OnLayoutChanged));

    /// <summary>行距 = 列距 × 本比例（默认 1.5）。</summary>
    public static readonly DependencyProperty RowSpacingRatioProperty = DependencyProperty.Register(
        nameof(RowSpacingRatio), typeof(double), typeof(HorizontalGridPanel),
        new PropertyMetadata(1.5, OnLayoutChanged));

    /// <summary>可视宽度：横向滚动时 MeasureOverride 拿到的宽度是 Infinity，必须外部注入。</summary>
    public static readonly DependencyProperty ViewportWidthProperty = DependencyProperty.Register(
        nameof(ViewportWidth), typeof(double), typeof(HorizontalGridPanel),
        new PropertyMetadata(double.NaN, OnLayoutChanged));

    public int Rows
    {
        get => (int)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    public double ColumnSpacing
    {
        get => (double)GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacingRatio
    {
        get => (double)GetValue(RowSpacingRatioProperty);
        set => SetValue(RowSpacingRatioProperty, value);
    }

    public double ViewportWidth
    {
        get => (double)GetValue(ViewportWidthProperty);
        set => SetValue(ViewportWidthProperty, value);
    }

    public double RowSpacing => ColumnSpacing * RowSpacingRatio;

    private static void OnLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((HorizontalGridPanel)d).InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        var rows = Math.Max(1, Rows);
        var cs = Math.Max(0, ColumnSpacing);
        var rs = Math.Max(0, RowSpacing);
        var iw = Math.Max(0, ItemWidth);
        var ih = Math.Max(0, ItemHeight);

        if (iw <= 0 || ih <= 0)
        {
            return new Size(0, 0);
        }

        // 用槽位尺寸 measure 子元素（不给 Infinity，也不拿 DesiredSize 回推槽位）
        var slot = new Size(iw, ih);
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Measure(slot);
        }

        // 列数只由外部可视宽决定（横滚时 availableSize.Width 是 Infinity）
        var vw = ViewportWidth;
        if (double.IsNaN(vw) || vw <= 0)
        {
            vw = double.IsInfinity(availableSize.Width) ? iw : availableSize.Width;
        }
        if (vw <= 0)
        {
            vw = iw;
        }

        var cols = Math.Max(1, (int)Math.Floor((vw + cs + 0.5) / (iw + cs)));

        // 高度严格 = rows 行（列数只影响宽度 → 不影响垂直布局 → 不会形成反馈环）
        var width = cols * iw + Math.Max(0, cols - 1) * cs;
        var height = rows * ih + (rows - 1) * rs;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rows = Math.Max(1, Rows);
        var cs = Math.Max(0, ColumnSpacing);
        var rs = Math.Max(0, RowSpacing);
        var iw = Math.Max(0, ItemWidth);
        var ih = Math.Max(0, ItemHeight);

        for (var i = 0; i < Children.Count; i++)
        {
            var row = i % rows;     // 列优先：先填满一列
            var col = i / rows;
            Children[i].Arrange(new Rect(col * (iw + cs), row * (ih + rs), iw, ih));
        }

        return finalSize;
    }
}
