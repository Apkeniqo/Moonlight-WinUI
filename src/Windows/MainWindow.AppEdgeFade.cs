using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI;

namespace MoonlightWinUI;

// 不依赖 UI 的视口策略：两侧强度只由真实可滚余量决定，行数只通过当前封面宽影响边带宽。
internal readonly struct AppEdgeViewportPlan
{
    internal AppEdgeViewportPlan(bool enabled, double width, double height, double band, float leftStrength, float rightStrength)
    {
        Enabled = enabled;
        Width = width;
        Height = height;
        Band = band;
        LeftStrength = leftStrength;
        RightStrength = rightStrength;
    }

    public bool Enabled { get; }
    public double Width { get; }
    public double Height { get; }
    public double Band { get; }
    public float LeftStrength { get; }
    public float RightStrength { get; }
}

internal static class AppEdgeFadePolicy
{
    public const double BandDipMin = 48;
    public const double BandDipMax = 64;
    public const double BoundaryEpsilonDip = 0.25;

    internal static AppEdgeViewportPlan GetPlan(double viewportWidth, double viewportHeight,
        double horizontalOffset, double scrollableWidth, double coverWidth)
    {
        if (!double.IsFinite(viewportWidth) || !double.IsFinite(viewportHeight) ||
            !double.IsFinite(horizontalOffset) || !double.IsFinite(scrollableWidth) ||
            viewportWidth < 32 || viewportHeight < 1 || scrollableWidth <= 0.5)
        {
            return default;
        }

        // 162 DIP 封面约 52 DIP；窄双行保底 48，宽卡封顶 64；极窄窗口避免左右遮罩重叠。
        var band = Math.Clamp(coverWidth > 0 ? coverWidth * 0.32 : viewportWidth * 0.075, BandDipMin, BandDipMax);
        band = Math.Min(band, viewportWidth * 0.22);
        if (band < 16 || viewportWidth < band * 2 + 16)
        {
            return default;
        }

        // 离开边界时逐渐建立，到边界或末尾平滑退回；刚越过浮点误差不算还能滚。
        var offset = Math.Max(0, horizontalOffset);
        var remaining = Math.Max(0, scrollableWidth - offset);
        var left = (float)Math.Clamp((offset - BoundaryEpsilonDip) / band, 0, 1);
        var right = (float)Math.Clamp((remaining - BoundaryEpsilonDip) / band, 0, 1);
        if (left <= 0 && right <= 0)
        {
            return default;
        }
        return new AppEdgeViewportPlan(true, viewportWidth, viewportHeight, band, left, right);
    }
}

public sealed partial class MainWindow
{
    // 原 XAML 始终直接显示；仅把 AppContentHost 的合成 Visual 在启用侧裁窄带，
    // 由同尺寸的清晰副本和上方多档真实高斯覆盖，外缘 alpha 降为零以露出 Mica。
    // AppScroll 保持不透明作为采样源；输出挂在同级非命中 Canvas，不改变布局或命中。
    internal const int AppEdgeBlurTierCount = 4;
    internal const int AppEdgeMaskSegments = 18;
    // Win2D GaussianBlurEffect.BlurAmount，单位 DIP；外强内弱，不是多层平移近似。
    internal static readonly float[] AppEdgeBlurTierSigmas = { 2.4f, 5.2f, 9.5f, 16f };

    private Compositor? _appEdgeCompositor;
    private ContainerVisual? _appEdgeRoot;
    private CompositionVisualSurface? _appEdgeSurface;
    private SpriteVisual? _appEdgeSharp;
    private SpriteVisual? _appEdgeSharpBandLeftVisual;
    private SpriteVisual? _appEdgeSharpBandRightVisual;
    private CompositionLinearGradientBrush? _appEdgeSharpMask;
    private Visual? _appEdgeSourceHostVisual;
    private CompositionClip? _appEdgeOriginalClip;
    private InsetClip? _appEdgeSourceClip;
    private bool _appEdgeSourceClipApplied;
    private readonly SpriteVisual?[] _appEdgeBlurLeft = new SpriteVisual?[AppEdgeBlurTierCount];
    private readonly SpriteVisual?[] _appEdgeBlurRight = new SpriteVisual?[AppEdgeBlurTierCount];
    private readonly CompositionLinearGradientBrush?[] _appEdgeBlurLeftMask = new CompositionLinearGradientBrush?[AppEdgeBlurTierCount];
    private readonly CompositionLinearGradientBrush?[] _appEdgeBlurRightMask = new CompositionLinearGradientBrush?[AppEdgeBlurTierCount];
    private bool _appEdgeAttached;
    private bool _appEdgeUnavailable;
    private bool _appEdgeUpdateQueued;
    private double _appEdgeMaskWidth = -1;
    private double _appEdgeMaskHeight = -1;
    private double _appEdgeMaskBand = -1;
    private float _appEdgeSharpLeft = -1;
    private float _appEdgeSharpRight = -1;
    private int _appEdgeClipState;
    private double _appEdgeClipWidth = -1;
    private double _appEdgeClipHeight = -1;
    private float _appEdgeClipLeftEnd = -1;
    private float _appEdgeClipRightStart = -1;

    // AppList.SizeChanged 可能发生在 ScrollViewer 的 extent 更新前；延迟到本轮布局提交后再读。
    private void QueueAppEdgeFade()
    {
        if (_appEdgeUpdateQueued || _mainWindowClosed)
        {
            return;
        }
        _appEdgeUpdateQueued = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _appEdgeUpdateQueued = false;
            UpdateEdgeFade();
        }))
        {
            _appEdgeUpdateQueued = false;
        }
    }

    /// <summary>
    /// 滚动/尺寸/列表变化后，只更新遮罩、原始层剪辑及叠加层可见性；不截图、不遍历卡片、不挂逐帧回调。
    /// </summary>
    private void UpdateEdgeFade()
    {
        if (_mainWindowClosed || _appEdgeUnavailable || HostPage.Visibility != Visibility.Visible)
        {
            DeactivateAppEdgeOptics();
            return;
        }

        try
        {
            var coverWidth = (AppList.ItemsSource as IEnumerable<AppEntry>)?.FirstOrDefault()?.CardWidth ?? 0;
            var plan = AppEdgeFadePolicy.GetPlan(AppScroll.ActualWidth, AppScroll.ActualHeight,
                AppScroll.HorizontalOffset, AppScroll.ScrollableWidth, coverWidth);
            if (!plan.Enabled)
            {
                DeactivateAppEdgeOptics();
                return;
            }

            if (_appEdgeCompositor is null)
            {
                CreateAppEdgeOptics();
            }

            if (Math.Abs(plan.Width - _appEdgeMaskWidth) > 0.01 ||
                Math.Abs(plan.Height - _appEdgeMaskHeight) > 0.01 ||
                Math.Abs(plan.Band - _appEdgeMaskBand) > 0.01)
            {
                ConfigureAppEdgeMasks(plan.Width, plan.Height, plan.Band);
            }

            if (plan.LeftStrength != _appEdgeSharpLeft || plan.RightStrength != _appEdgeSharpRight)
            {
                UpdateAppEdgeSharpMask(plan.Width, plan.Band, plan.LeftStrength, plan.RightStrength);
            }

            for (var i = 0; i < AppEdgeBlurTierCount; i++)
            {
                _appEdgeBlurLeft[i]!.Opacity = plan.LeftStrength;
                _appEdgeBlurLeft[i]!.IsVisible = plan.LeftStrength > 0;
                _appEdgeBlurRight[i]!.Opacity = plan.RightStrength;
                _appEdgeBlurRight[i]!.IsVisible = plan.RightStrength > 0;
            }

            ApplyAppEdgeClips(plan.Width, plan.Height, plan.Band,
                plan.LeftStrength > 0, plan.RightStrength > 0);
            if (!_appEdgeAttached)
            {
                // AppEdgeCanvas 是源层外层的同级节点，不是 AppScroll 的祖先或后代。
                ElementCompositionPreview.SetElementChildVisual(AppEdgeCanvas, _appEdgeRoot);
                _appEdgeAttached = true;
                LogDiag($"app edge optics: active=true width={plan.Width:F1} height={plan.Height:F1} " +
                        $"band={plan.Band:F1} cover={coverWidth:F1} offset={AppScroll.HorizontalOffset:F1} " +
                        $"scrollable={AppScroll.ScrollableWidth:F1} strengthL={plan.LeftStrength:F2} strengthR={plan.RightStrength:F2}");
            }
        }
        catch (Exception ex)
        {
            FallbackAppEdgeOptics(ex);
        }
    }

    private static CompositionLinearGradientBrush CreateAppEdgeMask(Compositor compositor)
    {
        var mask = compositor.CreateLinearGradientBrush();
        mask.StartPoint = Vector2.Zero;
        mask.MappingMode = CompositionMappingMode.Absolute;
        return mask;
    }

    // 不拉伸整张视口；采样坐标已是有效像素（DIP），不按屏幕缩放再除一次 DPI。
    private static CompositionSurfaceBrush CreateAppEdgeSource(Compositor compositor, CompositionVisualSurface surface)
    {
        var brush = compositor.CreateSurfaceBrush(surface);
        brush.Stretch = CompositionStretch.None;
        brush.HorizontalAlignmentRatio = 0;
        brush.VerticalAlignmentRatio = 0;
        brush.AnchorPoint = Vector2.Zero;
        return brush;
    }

    private static SpriteVisual CreateAppEdgeSharpBand(Compositor compositor,
        CompositionEffectFactory factory, CompositionVisualSurface surface, CompositionLinearGradientBrush mask)
    {
        var effect = factory.CreateBrush();
        effect.SetSourceParameter("source", CreateAppEdgeSource(compositor, surface));
        effect.SetSourceParameter("mask", mask);
        var sprite = compositor.CreateSpriteVisual();
        sprite.Brush = effect;
        sprite.IsVisible = false;
        return sprite;
    }

    private void CreateAppEdgeOptics()
    {
        var sourceVisual = ElementCompositionPreview.GetElementVisual(AppScroll);
        var compositor = sourceVisual.Compositor;
        var surface = compositor.CreateVisualSurface();
        surface.SourceVisual = sourceVisual;
        var root = compositor.CreateContainerVisual();

        // Win2D AlphaMaskEffect 在图内合成 alpha；不把渐变直接用作只接受 SurfaceBrush 的 CompositionMaskBrush。
        // 源与遮罩由 CompositionEffectBrush 的真实输入参数绑定，两侧/各档各自复用。
        var sharpMask = CreateAppEdgeMask(compositor);
        var sharpGraph = new AlphaMaskEffect
        {
            Name = "EdgeSharpMask",
            Source = new CompositionEffectSourceParameter("source"),
            AlphaMask = new CompositionEffectSourceParameter("mask"),
        };
        var sharpFactory = compositor.CreateEffectFactory(sharpGraph);
        var sharpEffect = sharpFactory.CreateBrush();
        sharpEffect.SetSourceParameter("source", CreateAppEdgeSource(compositor, surface));
        sharpEffect.SetSourceParameter("mask", sharpMask);
        // 清晰的整幅采样只保存为源，不绘制到宿主；下方两个窄带 sprite 各自复用同一 effect 工厂。
        var sharp = compositor.CreateSpriteVisual();
        sharp.Brush = sharpEffect;
        sharp.Size = Vector2.Zero;
        sharp.IsVisible = false;
        root.Children.InsertAtTop(sharp);
        var sharpLeft = CreateAppEdgeSharpBand(compositor, sharpFactory, surface, sharpMask);
        var sharpRight = CreateAppEdgeSharpBand(compositor, sharpFactory, surface, sharpMask);
        root.Children.InsertAtTop(sharpLeft);
        root.Children.InsertAtTop(sharpRight);

        _appEdgeCompositor = compositor;
        _appEdgeSurface = surface;
        _appEdgeRoot = root;
        _appEdgeSharp = sharp;
        _appEdgeSharpBandLeftVisual = sharpLeft;
        _appEdgeSharpBandRightVisual = sharpRight;
        _appEdgeSharpMask = sharpMask;
        _appEdgeSourceHostVisual = ElementCompositionPreview.GetElementVisual(AppContentHost);

        for (var i = 0; i < AppEdgeBlurTierCount; i++)
        {
            var blur = new GaussianBlurEffect
            {
                Name = "EdgeBlur",
                BlurAmount = AppEdgeBlurTierSigmas[i],
                BorderMode = EffectBorderMode.Hard,
                Optimization = EffectOptimization.Balanced,
                Source = new CompositionEffectSourceParameter("source"),
            };
            var masked = new AlphaMaskEffect
            {
                Name = "EdgeComposite",
                Source = blur,
                AlphaMask = new CompositionEffectSourceParameter("mask"),
            };
            var factory = compositor.CreateEffectFactory(masked);
            for (var side = 0; side < 2; side++)
            {
                var mask = CreateAppEdgeMask(compositor);
                var effect = factory.CreateBrush();
                effect.SetSourceParameter("source", CreateAppEdgeSource(compositor, surface));
                effect.SetSourceParameter("mask", mask);
                var sprite = compositor.CreateSpriteVisual();
                sprite.Brush = effect;
                sprite.Opacity = 0;
                sprite.IsVisible = false;
                // 清晰层在底、模糊层在上：上层按 alpha 覆盖底层，才能保住整体覆盖率而不漏底。
                root.Children.InsertAtTop(sprite);
                if (side == 0)
                {
                    _appEdgeBlurLeft[i] = sprite;
                    _appEdgeBlurLeftMask[i] = mask;
                }
                else
                {
                    _appEdgeBlurRight[i] = sprite;
                    _appEdgeBlurRightMask[i] = mask;
                }
            }
        }
    }

    private void ConfigureAppEdgeMasks(double width, double height, double band)
    {
        var compositor = _appEdgeCompositor!;
        var w = (float)width;
        var h = (float)height;
        var b = (float)band;
        _appEdgeSurface!.SourceSize = new Vector2(w, h);
        _appEdgeRoot!.Size = new Vector2(w, h);
        _appEdgeSharpMask!.EndPoint = new Vector2(w, 0);

        // 合成位置仍用完整视口；剪辑与可见性统一由 ApplyAppEdgeClips 在尺寸/边带/侧状态改变时更新。
        _appEdgeSharpBandLeftVisual!.Size = new Vector2(w, h);
        _appEdgeSharpBandRightVisual!.Size = new Vector2(w, h);
        _appEdgeSharpBandLeftVisual.Offset = Vector3.Zero;
        _appEdgeSharpBandRightVisual.Offset = Vector3.Zero;

        for (var i = 0; i < AppEdgeBlurTierCount; i++)
        {
            var tier = i;
            var left = _appEdgeBlurLeft[i]!;
            var right = _appEdgeBlurRight[i]!;
            left.Size = new Vector2(w, h);
            right.Size = new Vector2(w, h);
            left.Offset = Vector3.Zero;
            right.Offset = Vector3.Zero;

            var leftMask = _appEdgeBlurLeftMask[i]!;
            var rightMask = _appEdgeBlurRightMask[i]!;
            leftMask.EndPoint = new Vector2(w, 0);
            rightMask.EndPoint = new Vector2(w, 0);
            leftMask.ColorStops.Clear();
            rightMask.ColorStops.Clear();
            for (var step = 0; step <= AppEdgeMaskSegments; step++)
            {
                var fraction = step / (float)AppEdgeMaskSegments;
                var leftX = fraction * b;
                var leftAlpha = AppEdgeBandAlpha(tier, leftX, b);
                var rightX = w - b + fraction * b;
                var rightAlpha = AppEdgeBandAlpha(tier, (1 - fraction) * b, b);
                leftMask.ColorStops.Add(compositor.CreateColorGradientStop(leftX / w, Color.FromArgb(ToEdgeAlpha(leftAlpha), 255, 255, 255)));
                rightMask.ColorStops.Add(compositor.CreateColorGradientStop(rightX / w, Color.FromArgb(ToEdgeAlpha(rightAlpha), 255, 255, 255)));
            }
        }

        _appEdgeMaskWidth = width;
        _appEdgeMaskHeight = height;
        _appEdgeMaskBand = band;
        _appEdgeSharpLeft = -1;
        _appEdgeSharpRight = -1;
        LogDiag($"app edge optics: masks width={width:F1} height={height:F1} band={band:F1} " +
                $"sigmas={string.Join('/', AppEdgeBlurTierSigmas.Select(s => s.ToString("F1")))} tiers={AppEdgeBlurTierCount}");
    }

    /// <summary>
    /// 清晰层只在启用侧边带里被替换；未启用方向保持 alpha=1，中心与空白仍显示原画面。
    /// 模糊层在清晰层上方，不能直接按 1-t 叠加；先求上方覆盖 B，再解 B+(1-B)S=目标覆盖。
    /// </summary>
    private void UpdateAppEdgeSharpMask(double width, double band, float leftStrength, float rightStrength)
    {
        var compositor = _appEdgeCompositor!;
        var w = (float)width;
        var b = (float)band;
        var samples = new List<(float X, float Alpha)>(AppEdgeMaskSegments * 2 + 2);
        if (leftStrength > 0)
        {
            for (var step = 0; step <= AppEdgeMaskSegments; step++)
            {
                var d = step / (float)AppEdgeMaskSegments * b;
                samples.Add((d, AppEdgeSharpAlpha(d, b, leftStrength)));
            }
        }
        if (rightStrength > 0)
        {
            for (var step = 0; step <= AppEdgeMaskSegments; step++)
            {
                var d = step / (float)AppEdgeMaskSegments * b;
                samples.Add((w - d, AppEdgeSharpAlpha(d, b, rightStrength)));
            }
        }
        samples.Add((leftStrength > 0 ? b : 0, 1));
        samples.Add((rightStrength > 0 ? w - b : w, 1));
        // 同一位置只保留较低的 alpha（端点占位与边带轮廓重合时也取实际轮廓）。
        samples.Sort((a, c) => a.X != c.X ? a.X.CompareTo(c.X) : a.Alpha.CompareTo(c.Alpha));
        var stops = _appEdgeSharpMask!.ColorStops;
        stops.Clear();
        var previousX = -1f;
        foreach (var sample in samples)
        {
            if (Math.Abs(sample.X - previousX) < 0.001f)
            {
                continue;
            }
            stops.Add(compositor.CreateColorGradientStop(Math.Clamp(sample.X / w, 0, 1),
                Color.FromArgb(ToEdgeAlpha(sample.Alpha), 255, 255, 255)));
            previousX = sample.X;
        }
        _appEdgeSharpLeft = leftStrength;
        _appEdgeSharpRight = rightStrength;
    }

    // d 是从视口外缘向内的距离（DIP）。a 控通向真实背景的整体透明渐隐，t 控模糊→清晰的交叉量。
    private static float AppEdgeFade(float d, float band) => AppEdgeSmoothStep(0, band * 0.66f, d);
    private static float AppEdgeBlurMix(float d, float band) => 1 - AppEdgeSmoothStep(band * 0.08f, band * 0.92f, d);

    private float AppEdgeSharpAlpha(float d, float band, float strength)
    {
        var target = 1 - strength + strength * AppEdgeFade(d, band);
        var transparent = 1f;
        for (var i = 0; i < AppEdgeBlurTierCount; i++)
        {
            transparent *= 1 - strength * AppEdgeBandAlpha(i, d, band);
        }
        var above = 1 - transparent;
        if (above >= target - 0.00001f)
        {
            return 0;
        }
        return Math.Clamp((target - above) / (1 - above), 0, 1);
    }

    // 模糊层 alpha = a*t*w；四档权重总和为 1；外强内弱，各档真实高斯交叉淡化。
    private float AppEdgeBandAlpha(int tier, float d, float band)
    {
        var q1 = AppEdgeSmoothStep(band * 0.16f, band * 0.40f, d);
        var q2 = AppEdgeSmoothStep(band * 0.42f, band * 0.68f, d);
        var q3 = AppEdgeSmoothStep(band * 0.62f, band * 0.88f, d);
        var weight = tier switch
        {
            0 => q1 * q2 * q3,
            1 => q1 * q2 * (1 - q3),
            2 => q1 * (1 - q2),
            _ => 1 - q1,
        };
        return AppEdgeFade(d, band) * AppEdgeBlurMix(d, band) * weight;
    }

    private static float AppEdgeSmoothStep(float from, float to, float value)
    {
        var t = Math.Clamp((value - from) / (to - from), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static byte ToEdgeAlpha(float alpha) => (byte)MathF.Round(Math.Clamp(alpha, 0, 1) * 255);

    /// <summary>
    /// 只改合成 Visual.Clip，不动 XAML Opacity 或 UIElement.Clip。原层只保留未裁掉的部分；
    /// 每个启用侧各有一个清晰副本，二者边界像素对齐、互补而不重叠。未启用侧不绘制副本。
    /// </summary>
    private void ApplyAppEdgeClips(double width, double height, double band, bool leftActive, bool rightActive)
    {
        var state = (leftActive ? 1 : 0) | (rightActive ? 2 : 0);
        var w = (float)width;
        var h = (float)height;
        var b = (float)band;
        var scale = AppEdgeCanvas.XamlRoot?.RasterizationScale ?? 1;
        if (!double.IsFinite(scale) || scale <= 0) { scale = 1; }
        // 同一分界取整到物理像素：清晰副本与模糊层的 Clip 和工作区均复用它，避免接缝和重复叠加。
        // 缓存直接比较对齐后的分界，尺寸不变但 band 或 DPI 变化（切行数/切屏）也不会误复用。
        var leftEnd = (float)(Math.Round(b * scale) / scale);
        var rightStart = (float)(Math.Round((width - b) * scale) / scale);
        leftEnd = Math.Clamp(leftEnd, 0, w);
        rightStart = Math.Clamp(rightStart, 0, w);
        if (state == _appEdgeClipState && width == _appEdgeClipWidth && height == _appEdgeClipHeight &&
            leftEnd == _appEdgeClipLeftEnd && rightStart == _appEdgeClipRightStart)
        {
            return;
        }
        var sourceVisual = _appEdgeSourceHostVisual!;
        if (!_appEdgeSourceClipApplied)
        {
            _appEdgeOriginalClip = sourceVisual.Clip;
            _appEdgeSourceClip = _appEdgeCompositor!.CreateInsetClip();
            _appEdgeSourceClipApplied = true;
        }
        var leftClip = _appEdgeCompositor!.CreateInsetClip(0, 0, w - leftEnd, 0);
        var rightClip = _appEdgeCompositor!.CreateInsetClip(rightStart, 0, 0, 0);
        _appEdgeSharpBandLeftVisual!.Size = new Vector2(w, h);
        _appEdgeSharpBandRightVisual!.Size = new Vector2(w, h);
        _appEdgeSharpBandLeftVisual.Offset = Vector3.Zero;
        _appEdgeSharpBandRightVisual.Offset = Vector3.Zero;
        _appEdgeSharpBandLeftVisual.Clip = leftClip;
        _appEdgeSharpBandRightVisual.Clip = rightClip;
        _appEdgeSharpBandLeftVisual.IsVisible = leftActive;
        _appEdgeSharpBandRightVisual.IsVisible = rightActive;

        for (var i = 0; i < AppEdgeBlurTierCount; i++)
        {
            _appEdgeBlurLeft[i]!.Clip = leftClip;
            _appEdgeBlurRight[i]!.Clip = rightClip;
            _appEdgeBlurLeft[i]!.IsVisible = leftActive;
            _appEdgeBlurRight[i]!.IsVisible = rightActive;
        }

        _appEdgeSourceClip!.TopInset = 0;
        _appEdgeSourceClip.BottomInset = 0;
        _appEdgeSourceClip.LeftInset = leftActive ? leftEnd : 0;
        _appEdgeSourceClip.RightInset = rightActive ? w - rightStart : 0;
        // 中心与未启用方向仍直接显示原层；被裁的启用侧由同范围清晰+模糊副本接替。
        sourceVisual.Clip = _appEdgeSourceClip;
        _appEdgeClipState = state;
        _appEdgeClipWidth = width;
        _appEdgeClipHeight = height;
        _appEdgeClipLeftEnd = leftEnd;
        _appEdgeClipRightStart = rightStart;
    }

    private void RestoreAppEdgeSourceClip()
    {
        if (_appEdgeSourceClipApplied && _appEdgeSourceHostVisual is not null)
        {
            _appEdgeSourceHostVisual.Clip = _appEdgeOriginalClip;
        }
        _appEdgeSourceClipApplied = false;
        _appEdgeOriginalClip = null;
        _appEdgeSourceClip = null;
        _appEdgeClipState = 0;
        _appEdgeClipWidth = _appEdgeClipHeight = -1;
        _appEdgeClipLeftEnd = _appEdgeClipRightStart = -1;
    }

    private void DeactivateAppEdgeOptics()
    {
        RestoreAppEdgeSourceClip();
        if (!_appEdgeAttached)
        {
            return;
        }
        ElementCompositionPreview.SetElementChildVisual(AppEdgeCanvas, null);
        _appEdgeAttached = false;
        _appEdgeSharpBandLeftVisual!.IsVisible = false;
        _appEdgeSharpBandRightVisual!.IsVisible = false;
        for (var i = 0; i < AppEdgeBlurTierCount; i++)
        {
            _appEdgeBlurLeft[i]!.IsVisible = false;
            _appEdgeBlurRight[i]!.IsVisible = false;
        }
        LogDiag($"app edge optics: active=false offset={AppScroll.HorizontalOffset:F1} " +
                $"scrollable={AppScroll.ScrollableWidth:F1}; original clip restored");
    }

    private void FallbackAppEdgeOptics(Exception ex)
    {
        try { ElementCompositionPreview.SetElementChildVisual(AppEdgeCanvas, null); } catch { }
        try { RestoreAppEdgeSourceClip(); } catch { }
        _appEdgeAttached = false;
        _appEdgeUnavailable = true;
        LogDiag($"app edge optics: unavailable {ex.GetType().Name}: {ex.Message}; fallback=original list");
        // 绝不 Dispose XAML 共用的 compositor；只断开并释放本功能创建的引用。
        ClearAppEdgeOptics();
    }

    private void ClearAppEdgeOptics()
    {
        try { RestoreAppEdgeSourceClip(); } catch { }
        try { _appEdgeRoot?.Children.RemoveAll(); } catch { }
        _appEdgeSourceHostVisual = null;
        _appEdgeCompositor = null;
        _appEdgeRoot = null;
        _appEdgeSurface = null;
        _appEdgeSharp = null;
        _appEdgeSharpBandLeftVisual = null;
        _appEdgeSharpBandRightVisual = null;
        _appEdgeSharpMask = null;
        Array.Clear(_appEdgeBlurLeft);
        Array.Clear(_appEdgeBlurRight);
        Array.Clear(_appEdgeBlurLeftMask);
        Array.Clear(_appEdgeBlurRightMask);
        _appEdgeMaskWidth = _appEdgeMaskHeight = _appEdgeMaskBand = -1;
        _appEdgeSharpLeft = _appEdgeSharpRight = -1;
    }

    private void DisposeAppEdgeOptics()
    {
        try { DeactivateAppEdgeOptics(); } catch { }
        ClearAppEdgeOptics();
    }
}
