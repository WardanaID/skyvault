using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace SkyVault.App.Controls;

/// <summary>
/// Lightweight deterministic horizontal wrap panel for tag chips and filter pills
/// with configurable horizontal/vertical spacing and zero external package dependencies.
/// </summary>
public sealed class FlowWrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing),
        typeof(double),
        typeof(FlowWrapPanel),
        new PropertyMetadata(6.0, OnSpacingChanged));

    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing),
        typeof(double),
        typeof(FlowWrapPanel),
        new PropertyMetadata(6.0, OnSpacingChanged));

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnSpacingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FlowWrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width)
            ? double.PositiveInfinity
            : Math.Max(0.0, availableSize.Width);
        double hGap = Math.Max(0.0, HorizontalSpacing);
        double vGap = Math.Max(0.0, VerticalSpacing);

        double curX = 0.0;
        double curY = 0.0;
        double rowHeight = 0.0;
        double usedWidth = 0.0;

        var childAvailable = new Size(maxWidth, double.PositiveInfinity);

        for (int i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            if (child.Visibility == Visibility.Collapsed) continue;

            child.Measure(childAvailable);
            var desired = child.DesiredSize;

            if (curX > 0.0 && (curX + hGap + desired.Width) > maxWidth)
            {
                usedWidth = Math.Max(usedWidth, curX);
                curX = 0.0;
                curY += rowHeight + vGap;
                rowHeight = 0.0;
            }

            if (curX > 0.0)
            {
                curX += hGap;
            }

            curX += desired.Width;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        usedWidth = Math.Max(usedWidth, curX);
        double totalHeight = rowHeight > 0.0 ? (curY + rowHeight) : 0.0;

        return new Size(
            double.IsInfinity(maxWidth) ? usedWidth : Math.Min(maxWidth, usedWidth),
            totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double maxWidth = Math.Max(0.0, finalSize.Width);
        double hGap = Math.Max(0.0, HorizontalSpacing);
        double vGap = Math.Max(0.0, VerticalSpacing);

        double curX = 0.0;
        double curY = 0.0;
        double rowHeight = 0.0;

        for (int i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            if (child.Visibility == Visibility.Collapsed) continue;

            var desired = child.DesiredSize;
            double childW = Math.Min(desired.Width, maxWidth > 0 ? maxWidth : desired.Width);

            if (curX > 0.0 && maxWidth > 0 && (curX + hGap + childW) > maxWidth)
            {
                curX = 0.0;
                curY += rowHeight + vGap;
                rowHeight = 0.0;
            }

            if (curX > 0.0)
            {
                curX += hGap;
            }

            child.Arrange(new Rect(curX, curY, childW, desired.Height));
            curX += childW;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        double totalHeight = rowHeight > 0.0 ? (curY + rowHeight) : 0.0;
        return new Size(finalSize.Width, Math.Max(finalSize.Height, totalHeight));
    }
}
