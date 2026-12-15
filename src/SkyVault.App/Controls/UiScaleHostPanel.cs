using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.Core.Services;
using Windows.Foundation;

namespace SkyVault.App.Controls;

/// <summary>
/// True viewport-preserving UI scaling container for WinUI 3.
/// Measures and arranges its child at the inverse logical size (<c>W / scale, H / scale</c>) and applies
/// a crisp XAML <see cref="ScaleTransform"/> so UI scales from 75% to 200% edge-to-edge with zero clipping,
/// zero dead margins, exact pointer hit-testing, and zero layout cycles.
/// </summary>
public sealed class UiScaleHostPanel : Panel
{
    public static readonly DependencyProperty ScaleFactorProperty = DependencyProperty.Register(
        nameof(ScaleFactor),
        typeof(double),
        typeof(UiScaleHostPanel),
        new PropertyMetadata(1.0, OnScaleFactorChanged));

    private readonly ScaleTransform _scaleTransform = new() { ScaleX = 1.0, ScaleY = 1.0 };
    private readonly RectangleGeometry _clipGeometry = new();

    public double ScaleFactor
    {
        get => (double)GetValue(ScaleFactorProperty);
        set => SetValue(ScaleFactorProperty, value);
    }

    public UiScaleHostPanel()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Clip = _clipGeometry;
    }

    private static void OnScaleFactorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UiScaleHostPanel panel)
        {
            panel.InvalidateMeasure();
            panel.InvalidateArrange();
        }
    }

    private double GetClampedScale()
    {
        double raw = ScaleFactor;
        if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 0)
        {
            return 1.0;
        }

        double minScale = UiScalingPolicy.MinUiScalePercent / 100.0;
        double maxScale = UiScalingPolicy.MaxUiScalePercent / 100.0;
        return Math.Clamp(raw, minScale, maxScale);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double scale = GetClampedScale();
        bool widthInfinite = double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width);
        bool heightInfinite = double.IsInfinity(availableSize.Height) || double.IsNaN(availableSize.Height);

        double logicalW = widthInfinite ? double.PositiveInfinity : Math.Max(1.0, availableSize.Width / scale);
        double logicalH = heightInfinite ? double.PositiveInfinity : Math.Max(1.0, availableSize.Height / scale);
        var childMeasureSize = new Size(logicalW, logicalH);

        double maxDesiredW = 0.0;
        double maxDesiredH = 0.0;

        for (int i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            child.Measure(childMeasureSize);
            maxDesiredW = Math.Max(maxDesiredW, child.DesiredSize.Width);
            maxDesiredH = Math.Max(maxDesiredH, child.DesiredSize.Height);
        }

        double resultW = widthInfinite ? maxDesiredW * scale : availableSize.Width;
        double resultH = heightInfinite ? maxDesiredH * scale : availableSize.Height;
        return new Size(resultW, resultH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double scale = GetClampedScale();
        bool isIdentity = Math.Abs(scale - 1.0) < 0.0005;

        double logicalW = Math.Max(1.0, finalSize.Width / scale);
        double logicalH = Math.Max(1.0, finalSize.Height / scale);

        _scaleTransform.ScaleX = scale;
        _scaleTransform.ScaleY = scale;
        _clipGeometry.Rect = new Rect(0, 0, Math.Max(0.0, finalSize.Width), Math.Max(0.0, finalSize.Height));

        var arrangeRect = new Rect(0, 0, logicalW, logicalH);
        for (int i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            if (isIdentity)
            {
                if (ReferenceEquals(child.RenderTransform, _scaleTransform))
                {
                    child.RenderTransform = null;
                }
            }
            else
            {
                child.RenderTransformOrigin = new Point(0, 0);
                if (!ReferenceEquals(child.RenderTransform, _scaleTransform))
                {
                    child.RenderTransform = _scaleTransform;
                }
            }

            child.Arrange(arrangeRect);
        }

        return finalSize;
    }
}
