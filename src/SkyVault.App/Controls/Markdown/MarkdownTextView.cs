using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Services;
using SkyVault.Core.Markdown;
using SkyVault.Core.Services;

namespace SkyVault.App.Controls;

/// <summary>
/// Native WinUI 3 GitHub-Flavored Markdown viewer styled for SkyVault dark and light themes.
/// Renders headings, rich inline spans, clickable off-thread hyperlinks, lists, task items,
/// blockquotes, GitHub alerts, code blocks, tables, and thematic breaks.
/// </summary>
public sealed partial class MarkdownTextView : Grid
{
    private static readonly FontFamily MonospaceFont = new("Cascadia Mono, Consolas, Courier New");

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown),
        typeof(string),
        typeof(MarkdownTextView),
        new PropertyMetadata(string.Empty, OnMarkdownPropertyChanged));

    public static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.Register(
        nameof(BaseFontSize),
        typeof(double),
        typeof(MarkdownTextView),
        new PropertyMetadata(12.5, OnMarkdownPropertyChanged));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public double BaseFontSize
    {
        get => (double)GetValue(BaseFontSizeProperty);
        set => SetValue(BaseFontSizeProperty, value);
    }

    private readonly StackPanel _rootStack;
    private double _lastRenderedTextScaleFactor = 1.0;

    public MarkdownTextView()
    {
        _rootStack = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Children.Add(_rootStack);
        ActualThemeChanged += (_, _) => RebuildVisualTree();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UiScalingService.Instance.ScaleChanged -= OnUiScaleChanged;
        UiScalingService.Instance.ScaleChanged += OnUiScaleChanged;
        RefreshTextScale();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UiScalingService.Instance.ScaleChanged -= OnUiScaleChanged;
    }

    private void OnUiScaleChanged(object? sender, EventArgs e)
    {
        RefreshTextScale();
    }

    public void RefreshTextScale()
    {
        double currentFactor = UiScalingService.Instance.TextScaleFactor;
        if (Math.Abs(currentFactor - _lastRenderedTextScaleFactor) > 0.001)
        {
            RebuildVisualTree();
        }
    }

    private static void OnMarkdownPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MarkdownTextView view)
        {
            view.RebuildVisualTree();
        }
    }

    private void RebuildVisualTree()
    {
        _rootStack.Children.Clear();

        string raw = Markdown;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var blocks = MarkdownParser.Parse(raw);
        var palette = ThemePalette.ForTheme(ActualTheme);
        double rawBaseSize = BaseFontSize > 0 ? BaseFontSize : 12.5;
        _lastRenderedTextScaleFactor = UiScalingService.Instance.TextScaleFactor;
        double baseSize = UiScalingPolicy.ComputeScaledFontSize(rawBaseSize, UiScalingService.Instance.TextScalePercent);

        foreach (var block in blocks)
        {
            var element = RenderBlock(block, palette, baseSize, listDepth: 0);
            if (element is not null)
            {
                _rootStack.Children.Add(element);
            }
        }
    }

    private static UIElement? RenderBlock(
        MarkdownBlock block,
        ThemePalette palette,
        double baseSize,
        int listDepth)
    {
        return block switch
        {
            MarkdownHeadingBlock heading => RenderHeading(heading, palette, baseSize),
            MarkdownParagraphBlock paragraph => CreateRichTextBlock(
                paragraph.Inlines,
                palette,
                baseSize,
                palette.PrimaryText,
                FontWeights.Normal),
            MarkdownListBlock list => RenderList(list, palette, baseSize, listDepth),
            MarkdownCodeBlock code => RenderCodeBlock(code, palette, baseSize),
            MarkdownQuoteBlock quote => RenderQuoteBlock(quote, palette, baseSize, listDepth),
            MarkdownTableBlock table => RenderTableBlock(table, palette, baseSize),
            MarkdownThematicBreakBlock => new Border
            {
                Height = 1,
                Background = palette.DividerBrush,
                Margin = new Thickness(0, 4, 0, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch
            },
            _ => null
        };
    }
}
