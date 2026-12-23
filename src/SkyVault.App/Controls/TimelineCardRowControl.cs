using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;

namespace SkyVault.App.Controls;

/// <summary>
/// High-performance single-row card pool panel used inside row-virtualized <see cref="ListView"/> templates.
/// Reuses its pooled <see cref="FootageCardControl"/> children across ListView container recycles
/// (zero XAML instantiation or visual-tree churn during rapid scrolling over 1,000+ clips).
/// </summary>
public sealed class TimelineCardRowControl : Panel
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(
        nameof(Row),
        typeof(TimelineRowEntry),
        typeof(TimelineCardRowControl),
        new PropertyMetadata(null, OnRowChanged));

    public static readonly DependencyProperty ColumnSpacingProperty = DependencyProperty.Register(
        nameof(ColumnSpacing),
        typeof(double),
        typeof(TimelineCardRowControl),
        new PropertyMetadata(TimelineScrubberCalculator.DefaultColumnSpacing, OnLayoutPropertyChanged));

    private readonly List<FootageCardControl> _cardPool = [];
    private int _activeCols = 1;
    private int _activeVisibleCount;
    private double _activeCardHeight = TimelineScrubberCalculator.DefaultCardHeight;

    public event EventHandler<FootageCardEventArgs>? CardLoaded;
    public event EventHandler<FootageCardEventArgs>? CardPointerEntered;
    public event EventHandler<FootageCardEventArgs>? CardPointerExited;
    public event EventHandler<FootageCardEventArgs>? CardTapped;

    public TimelineRowEntry? Row
    {
        get => (TimelineRowEntry?)GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    public double ColumnSpacing
    {
        get => (double)GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    private static void OnRowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TimelineCardRowControl control)
        {
            control.BindRow(e.NewValue as TimelineRowEntry);
        }
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TimelineCardRowControl control)
        {
            control.InvalidateMeasure();
        }
    }

    private void BindRow(TimelineRowEntry? row)
    {
        if (row is null || row.IsHeader || row.Items.Count == 0)
        {
            _activeVisibleCount = 0;
            for (int i = 0; i < _cardPool.Count; i++)
            {
                var card = _cardPool[i];
                card.Item = null;
                card.Visibility = Visibility.Collapsed;
            }
            Margin = new Thickness(0);
            InvalidateMeasure();
            return;
        }

        int cols = Math.Max(1, row.Columns);
        int itemCount = row.Items.Count;
        double cardHeight = Math.Max(120, Math.Round(row.CardHeight));

        EnsurePoolSize(itemCount);

        for (int i = 0; i < _cardPool.Count; i++)
        {
            var card = _cardPool[i];
            if (i < itemCount)
            {
                card.Visibility = Visibility.Visible;
                card.Item = row.Items[i];
            }
            else
            {
                card.Item = null;
                card.Visibility = Visibility.Collapsed;
            }
        }

        bool metricsChanged = _activeCols != cols ||
                              _activeVisibleCount != itemCount ||
                              Math.Abs(_activeCardHeight - cardHeight) > 0.5;

        _activeCols = cols;
        _activeVisibleCount = itemCount;
        _activeCardHeight = cardHeight;

        var desiredMargin = new Thickness(0, 0, 0, row.BottomMarginPx);
        if (Margin != desiredMargin)
        {
            Margin = desiredMargin;
        }

        if (metricsChanged)
        {
            InvalidateMeasure();
        }
    }

    private void EnsurePoolSize(int needed)
    {
        while (_cardPool.Count < needed)
        {
            var card = new FootageCardControl();
            card.CardLoaded += OnPooledCardLoaded;
            card.CardPointerEntered += OnPooledCardPointerEntered;
            card.CardPointerExited += OnPooledCardPointerExited;
            card.CardTapped += OnPooledCardTapped;
            _cardPool.Add(card);
            Children.Add(card);
        }
    }

    private void OnPooledCardLoaded(object? sender, FootageCardEventArgs e) => CardLoaded?.Invoke(this, e);
    private void OnPooledCardPointerEntered(object? sender, FootageCardEventArgs e) => CardPointerEntered?.Invoke(this, e);
    private void OnPooledCardPointerExited(object? sender, FootageCardEventArgs e) => CardPointerExited?.Invoke(this, e);
    private void OnPooledCardTapped(object? sender, FootageCardEventArgs e) => CardTapped?.Invoke(this, e);

    private (int ItemWidth, int ItemHeight, int GapX, int SafeContainerWidth) ComputeRowMetrics(double rawWidth)
    {
        int containerW = double.IsInfinity(rawWidth) || double.IsNaN(rawWidth) || rawWidth <= 0
            ? 1040
            : Math.Max(180, (int)Math.Floor(rawWidth));

        int cols = Math.Max(1, _activeCols);
        int gapX = Math.Max(0, (int)Math.Round(ColumnSpacing));
        int itemW = Math.Max(120, (containerW - ((cols - 1) * gapX)) / cols);
        int itemH = Math.Max(120, (int)Math.Round(_activeCardHeight));
        return (itemW, itemH, gapX, containerW);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (itemW, itemH, _, containerW) = ComputeRowMetrics(availableSize.Width);
        if (_activeVisibleCount <= 0)
        {
            return new Size(containerW, 0);
        }

        var childSize = new Size(itemW, itemH);
        int count = Math.Min(_activeVisibleCount, _cardPool.Count);
        for (int i = 0; i < count; i++)
        {
            _cardPool[i].Measure(childSize);
        }

        return new Size(containerW, itemH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (itemW, itemH, gapX, _) = ComputeRowMetrics(finalSize.Width);
        int count = Math.Min(_activeVisibleCount, _cardPool.Count);
        for (int i = 0; i < count; i++)
        {
            double x = i * (itemW + gapX);
            _cardPool[i].Arrange(new Rect(x, 0, itemW, itemH));
        }

        return new Size(finalSize.Width, Math.Max(finalSize.Height, count == 0 ? 0 : itemH));
    }
}
