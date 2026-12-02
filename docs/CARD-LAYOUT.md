# 应用卡片布局问题（完整描述）

> 用途：给外部模型/接手者分析用。含目标、症状时间线、先后尝试、当前实现、验证数据、未确认点。
> 代码位置：`src/Windows/MainWindow.xaml`（模板与 `AppScroll`）、`src/Windows/MainWindow.xaml.cs::UpdateAppCardSize`、
> `src/Ui/HorizontalGridPanel.cs`、`src/Net/HostApi.cs::AppEntry`。

## 1. 目标

主机详情页（`HostPage`）显示 Sunshine 主机的应用卡片：

- 固定 **2 行**（设置里可切 1 行），**列优先**填充，横向滚动；
- 列间距 20，**行间距 = 列间距 × 1.5 = 30**；
- 卡片宽高比 170 : 240（封面）；
- 卡片尺寸随窗口高度自适应，两行必须**完整显示不裁切**；
- 切换行数、拖动窗口大小时不得崩溃、不得抖动。

## 2. 技术栈

WinUI 3 / Windows App SDK 1.7，.NET 8，unpackaged。
卡片面板是自定义 `Panel`（`HorizontalGridPanel`），放在横向 `ScrollViewer` 里的 `ItemsControl`。

## 3. 症状时间线（按发生顺序）

1. **"双行应用卡片的上下间距有点大，把双行下的卡片大小调大一些"**
   —— 由此开始改动尺寸计算。
2. 改尺寸后：**"间距没变小，下面的卡片反而被裁了"**。
3. 再改：**"还是太宽"**、**"上下还是太宽了，而且下行卡片的文字被裁掉了"**。
4. 又改：**"为什么双行的卡片变这么大？"**。
5. 期间发现：**"切换到单行会直接闪退"**。
6. 最后一次：**"还是没解决"**。

## 4. 已定位的三个根因

### 4.1 依赖环 → `LayoutCycleException`（闪退）

`AppScroll` 原本是：

```xml
<ScrollViewer x:Name="AppScroll" Grid.Row="0" Grid.RowSpan="3" Margin="0,44,0,0"
              VerticalAlignment="Center" ...>
```

`VerticalAlignment="Center"` 时 `ScrollViewer` 高度 = 内容 `DesiredSize`，
而内容高度又由卡片尺寸决定 → 用 `AppScroll.ActualHeight` 算卡片尺寸就是**依赖环**：

```
改卡片尺寸 → 内容变高 → AppScroll.ActualHeight 变 → 再算卡片尺寸 → …
```

`SizeChanged` 在布局递归内同步触发，3 次不收敛就抛
`Microsoft.UI.Xaml.LayoutCycleException`（`startup-error.txt` 有记录）。

**日志证据**（旧公式时期）：

```
app cards: available=314 (appScroll=0    hostPage=410) rows=2 cardH=96
app cards: available=338 (appScroll=338  hostPage=410) rows=2 cardH=113
app cards: available=345 (appScroll=345  hostPage=410) rows=2 cardH=117
app cards: available=350 ... 356 ... 363 ... 366        ← 一路递变，不收敛
```

### 4.2 面板从 `DesiredSize` 反推槽位尺寸

```csharp
// 旧实现
children[i].Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
itemWidth  = Max(itemWidth,  children[i].DesiredSize.Width);
itemHeight = Max(itemHeight, children[i].DesiredSize.Height);
```

三个问题：`DesiredSize` **包含 Margin**；首帧子元素还是 0（先排成 1 列再跳）；
标题文本高度随字体/内容抖动 → 任何基于它的公式都不稳定。

### 4.3 卡片模板高度不是常量

模板是 `StackPanel`（封面 + 标题），高度 = `CardHeight + 标题实测高 + Spacing + Padding + Margin`，
其中标题实测高会变。于是"按行数精确分配高度"从一开始就不可能成立。

## 5. 修复后的实现

### 5.1 面板：槽位尺寸改为 DP 注入

`HorizontalGridPanel` 新增/改造：

| DP | 含义 |
|---|---|
| `Rows` | 行数 |
| `ItemWidth` / `ItemHeight` | 槽位尺寸（由页面注入） |
| `ColumnSpacing` | 列间距 |
| `RowSpacingRatio` | 行距 = 列距 × 该比例（默认 1.5） |
| `ViewportWidth` | 可视宽度（横滚时 `availableSize.Width` 是 `Infinity`，必须外部给） |

```csharp
// MeasureOverride 关键部分
var slot = new Size(iw, ih);
for (var i = 0; i < Children.Count; i++) Children[i].Measure(slot);

var cols = Math.Max(1, (int)Math.Floor((vw + cs + 0.5) / (iw + cs)));  // 只由视口宽决定
return new Size(cols * iw + (cols - 1) * cs,      // 宽：列数决定（横向滚动）
                rows * ih + (rows - 1) * rs);     // 高：严格等于行数（不形成垂直反馈）

// ArrangeOverride：列优先
var row = i % rows;  var col = i / rows;
Children[i].Arrange(new Rect(col * (iw + cs), row * (ih + rs), iw, ih));
```

### 5.2 模板：固定高度 Grid

```xml
<Grid Height="{x:Bind SlotHeight, Mode=OneWay}" RowSpacing="4" Padding="0,0,0,4">
    <Grid.RowDefinitions>
        <RowDefinition Height="*" />    <!-- 封面 -->
        <RowDefinition Height="40" />   <!-- 标题：固定 -->
    </Grid.RowDefinitions>
    <Border Grid.Row="0" Width="{x:Bind CardWidth}" Height="{x:Bind CardHeight}"
            HorizontalAlignment="Center" CornerRadius="8"/>
    <TextBlock Grid.Row="1" Text="{x:Bind Title}" MaxLines="1"
               TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
</Grid>
```

`AppEntry`：

```csharp
public double SlotHeight => _cardHeight + CardCaptionHeight;   // CardCaptionHeight = 48 (40+4+4)
```

### 5.3 页面：切断环 + 精确公式

```xml
<!-- ScrollViewer 用 Stretch：视口高只由窗口决定；居中交给 ItemsControl -->
<ScrollViewer x:Name="AppScroll" VerticalAlignment="Stretch"
              VerticalScrollBarVisibility="Disabled" VerticalScrollMode="Disabled"
              HorizontalScrollBarVisibility="Hidden" HorizontalScrollMode="Enabled">
    <ItemsControl x:Name="AppList" Padding="16" VerticalAlignment="Center">
        <ItemsPanelTemplate>
            <local:HorizontalGridPanel Rows="2" ColumnSpacing="20" />
        </ItemsPanelTemplate>
```

```csharp
var scrollerH = AppScroll.ActualHeight;
if (scrollerH <= 0) return;                     // 首帧无尺寸，等 SizeChanged

var rows = _settings.AppCardRows == 1 ? 1 : 2;
var columnSpacing = rows == 1 ? 32 : 20;
var rowSpacing = columnSpacing * 1.5;

const double listPadding = 32;                  // ItemsControl Padding 16*2
var availH = scrollerH - listPadding - 1;       // 1epx 余量，保证不溢出

var slotH  = (availH - (rows - 1) * rowSpacing) / rows;
var coverH = Math.Floor(slotH - 48);            // 向下取整
coverH = Math.Clamp(coverH, 90, 320);
var finalSlotH = coverH + 48;
var coverW = Math.Round(coverH * 170.0 / 240.0);

var panelH = rows * finalSlotH + (rows - 1) * rowSpacing;
if (panelH > availH + 0.5) return;              // 放不下就保持上次尺寸，避免振荡

// 注入面板
panel.Rows = rows;
panel.ColumnSpacing = columnSpacing;
panel.ItemWidth = coverW;
panel.ItemHeight = finalSlotH;
panel.ViewportWidth = AppScroll.ActualWidth - listPadding;
```

### 5.4 防循环四件套

```csharp
private void QueueAppCardSizeUpdate()
{
    if (_cardUpdateQueued) return;                  // ① 合并
    _cardUpdateQueued = true;
    DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>   // ② 移出本次布局递归
    {
        _cardUpdateQueued = false;
        UpdateAppCardSize();
    });
}
// ③ 1epx 死区：尺寸没实质变化直接返回
if (rows == _lastCardRows && Math.Abs(finalSlotH - _lastCardAvailable) < 1.0) return;
// ④ 校验 panelH <= availH
```

## 6. 验证数据（真实日志）

```
app cards: availH=333 rowGap=30 rows=2 coverH=103 coverW=73 slotH=151 panelH=332
app cards: availH=333 rowGap=30 rows=2 coverH=103 coverW=73 slotH=151 panelH=332
```

| 项 | 值 | 校验 |
|---|---|---|
| 可用高度 | 333 | `AppScroll.ActualHeight(366) - 32 - 1` |
| 行距 | 30 | 列距 20 × 1.5 ✓ |
| 单行槽位 | 151 | `(333-30)/2 = 151.5` → 151 |
| 封面高 | 103 | `151 - 48` |
| 两行总高 | **332** | `2×151 + 30` ≤ 333 ✓ |
| 重排次数 | **2 次** | 无循环 ✓ |

## 7. 未确认 / 可能残留的问题

1. **视觉确认**：两行是否完整、行距是否明显大于列距（缺少最终人工确认截图）。
2. **窗口极小**：`availH` 小到 `coverH` 触底（90）时 `panelH` 可能仍 > `availH`，
   当前策略是"保持上次尺寸"（不裁不抖），但此时卡片会溢出可视区，**没有降级方案**
   （可选：动态降行数 或 允许垂直滚动）。
3. **DPI**：布局用 epx，理论上与缩放无关；但未在 150%/200% 下逐一验证。
4. **最大化/还原**：尚未逐帧检查是否单调、无振荡。
5. **悬停放大**：`ItemWidth = coverW` 且卡片 `HorizontalAlignment="Center"`，
   悬停放大若超过槽位，视口边缘的卡片仍可能被裁（之前用 ×1.05 留余量，现在没有）。
