using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.Core.Markdown;
using SkyVault.Core.Services;
using Windows.UI;
using Windows.UI.Text;

namespace SkyVault.App.Controls;

/// <summary>
/// Native WinUI 3 GitHub-Flavored Markdown viewer styled for SkyVault dark and light themes.
/// Renders headings, rich inline spans, clickable off-thread hyperlinks, lists, task items,
/// blockquotes, GitHub alerts, code blocks, tables, and thematic breaks.
/// </summary>
public sealed class MarkdownTextView : Grid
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

    private static UIElement RenderHeading(MarkdownHeadingBlock heading, ThemePalette palette, double baseSize)
    {
        (double size, FontWeight weight, Brush fg, bool showUnderline) = heading.Level switch
        {
            1 => (baseSize + 4.5, FontWeights.Bold, palette.PrimaryText, true),
            2 => (baseSize + 2.5, FontWeights.Bold, palette.PrimaryText, true),
            3 => (baseSize + 1.0, FontWeights.SemiBold, palette.PrimaryText, false),
            4 => (baseSize + 0.25, FontWeights.SemiBold, palette.PrimaryText, false),
            5 => (baseSize, FontWeights.SemiBold, palette.PrimaryText, false),
            _ => (baseSize, FontWeights.SemiBold, palette.SecondaryText, false)
        };

        var rtb = CreateRichTextBlock(heading.Inlines, palette, size, fg, weight);
        if (!showUnderline)
        {
            rtb.Margin = new Thickness(0, 2, 0, 0);
            return rtb;
        }

        return new Border
        {
            BorderBrush = palette.DividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 2, 0, 4),
            Margin = new Thickness(0, 2, 0, 0),
            Child = rtb
        };
    }

    private static UIElement RenderList(
        MarkdownListBlock list,
        ThemePalette palette,
        double baseSize,
        int listDepth)
    {
        var listPanel = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        foreach (var item in list.Items)
        {
            var row = new Grid
            {
                ColumnSpacing = 8,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            FrameworkElement markerElement;
            if (item.TaskChecked.HasValue)
            {
                bool isChecked = item.TaskChecked.Value;
                markerElement = new Border
                {
                    Width = 14,
                    Height = 14,
                    CornerRadius = new CornerRadius(3.5),
                    Margin = new Thickness(0, 2, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = isChecked ? palette.TaskCheckedFill : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                    BorderBrush = isChecked ? palette.TaskCheckedBorder : palette.SecondaryText,
                    BorderThickness = new Thickness(1.25),
                    Child = isChecked
                        ? new TextBlock
                        {
                            Text = "\u2713",
                            FontSize = 9.5,
                            FontWeight = FontWeights.Bold,
                            Foreground = palette.TaskCheckedBorder,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, -1, 0, 0)
                        }
                        : null
                };
            }
            else if (list.IsOrdered)
            {
                markerElement = new TextBlock
                {
                    Text = $"{item.Number}.",
                    FontSize = baseSize,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = palette.SecondaryText,
                    MinWidth = 16,
                    TextAlignment = Microsoft.UI.Xaml.TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    LineHeight = Math.Round(baseSize * 1.45)
                };
            }
            else
            {
                string bulletGlyph = listDepth switch
                {
                    0 => "\u2022",
                    1 => "\u25E6",
                    _ => "\u25AA"
                };

                markerElement = new TextBlock
                {
                    Text = bulletGlyph,
                    FontSize = baseSize,
                    FontWeight = FontWeights.Bold,
                    Foreground = listDepth == 0 ? palette.LinkForeground : palette.SecondaryText,
                    MinWidth = 10,
                    TextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    LineHeight = Math.Round(baseSize * 1.45)
                };
            }

            Grid.SetColumn(markerElement, 0);
            row.Children.Add(markerElement);

            var contentStack = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            if (item.Inlines.Count > 0)
            {
                Brush itemTextBrush = item.TaskChecked == true ? palette.SecondaryText : palette.PrimaryText;
                contentStack.Children.Add(CreateRichTextBlock(item.Inlines, palette, baseSize, itemTextBrush, FontWeights.Normal));
            }

            foreach (var subBlock in item.SubBlocks)
            {
                var renderedSub = RenderBlock(subBlock, palette, baseSize, listDepth + 1);
                if (renderedSub is not null)
                {
                    contentStack.Children.Add(renderedSub);
                }
            }

            Grid.SetColumn(contentStack, 1);
            row.Children.Add(contentStack);
            listPanel.Children.Add(row);
        }

        return listPanel;
    }

    private static UIElement RenderCodeBlock(MarkdownCodeBlock codeBlock, ThemePalette palette, double baseSize)
    {
        var innerStack = new StackPanel { Spacing = 4 };

        if (!string.IsNullOrWhiteSpace(codeBlock.Language))
        {
            innerStack.Children.Add(new TextBlock
            {
                Text = codeBlock.Language.ToUpperInvariant(),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = palette.MutedText
            });
        }

        var codeScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = codeBlock.Code,
                FontFamily = MonospaceFont,
                FontSize = Math.Max(11, baseSize - 1),
                Foreground = palette.CodeBlockText,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.NoWrap
            }
        };

        innerStack.Children.Add(codeScroller);

        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Background = palette.CodeBlockBackground,
            BorderBrush = palette.CodeBlockBorder,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = innerStack
        };
    }

    private static UIElement RenderQuoteBlock(
        MarkdownQuoteBlock quote,
        ThemePalette palette,
        double baseSize,
        int listDepth)
    {
        var (accentBrush, bgBrush, iconSymbol, alertLabel) = ResolveAlertStyle(quote.AlertKind, palette);

        var innerStack = new StackPanel
        {
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        if (quote.AlertKind.HasValue && alertLabel is not null)
        {
            var headerRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6
            };
            headerRow.Children.Add(new VaultIcon
            {
                Symbol = iconSymbol,
                FontSize = 12,
                Foreground = accentBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            headerRow.Children.Add(new TextBlock
            {
                Text = alertLabel,
                FontSize = baseSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = accentBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            innerStack.Children.Add(headerRow);
        }

        Brush quoteTextOverride = quote.AlertKind.HasValue ? palette.PrimaryText : palette.SecondaryText;
        foreach (var innerBlock in quote.Blocks)
        {
            if (innerBlock is MarkdownParagraphBlock innerPara)
            {
                innerStack.Children.Add(CreateRichTextBlock(
                    innerPara.Inlines,
                    palette,
                    baseSize,
                    quoteTextOverride,
                    FontWeights.Normal));
            }
            else
            {
                var rendered = RenderBlock(innerBlock, palette, baseSize, listDepth);
                if (rendered is not null)
                {
                    innerStack.Children.Add(rendered);
                }
            }
        }

        return new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Background = bgBrush,
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = innerStack
        };
    }

    private static UIElement RenderTableBlock(MarkdownTableBlock table, ThemePalette palette, double baseSize)
    {
        int colCount = table.Headers.Count;
        var grid = new Grid();

        for (int c = 0; c < colCount; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        int totalRows = 1 + table.Rows.Count;
        for (int r = 0; r < totalRows; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        // Header Row
        for (int c = 0; c < colCount; c++)
        {
            var alignment = c < table.Alignments.Count ? table.Alignments[c] : MarkdownTableAlignment.Left;
            var rtb = CreateRichTextBlock(
                table.Headers[c],
                palette,
                Math.Max(11, baseSize - 0.5),
                palette.PrimaryText,
                FontWeights.SemiBold,
                alignment);
            rtb.MaxWidth = 260;

            var cellBorder = new Border
            {
                Background = palette.TableHeaderBackground,
                BorderBrush = palette.TableBorder,
                BorderThickness = new Thickness(c == 0 ? 0 : 1, 0, 0, table.Rows.Count > 0 ? 1 : 0),
                Padding = new Thickness(9, 6, 9, 6),
                MinWidth = 64,
                Child = rtb
            };
            Grid.SetRow(cellBorder, 0);
            Grid.SetColumn(cellBorder, c);
            grid.Children.Add(cellBorder);
        }

        // Data Rows
        for (int r = 0; r < table.Rows.Count; r++)
        {
            var rowCells = table.Rows[r];
            Brush? rowBg = (r % 2 == 1) ? palette.TableRowAltBackground : null;

            for (int c = 0; c < colCount; c++)
            {
                var alignment = c < table.Alignments.Count ? table.Alignments[c] : MarkdownTableAlignment.Left;
                var cellInlines = c < rowCells.Count ? rowCells[c] : Array.Empty<MarkdownInline>();
                var rtb = CreateRichTextBlock(
                    cellInlines,
                    palette,
                    Math.Max(11, baseSize - 0.5),
                    palette.PrimaryText,
                    FontWeights.Normal,
                    alignment);
                rtb.MaxWidth = 260;

                var cellBorder = new Border
                {
                    Background = rowBg,
                    BorderBrush = palette.TableBorder,
                    BorderThickness = new Thickness(c == 0 ? 0 : 1, r == 0 ? 0 : 1, 0, 0),
                    Padding = new Thickness(9, 5, 9, 5),
                    MinWidth = 64,
                    Child = rtb
                };
                Grid.SetRow(cellBorder, r + 1);
                Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
        }

        return new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderBrush = palette.TableBorder,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = grid
            }
        };
    }

    private static RichTextBlock CreateRichTextBlock(
        IReadOnlyList<MarkdownInline> inlines,
        ThemePalette palette,
        double fontSize,
        Brush foreground,
        FontWeight fontWeight,
        MarkdownTableAlignment alignment = MarkdownTableAlignment.Left)
    {
        var paragraph = new Paragraph
        {
            LineHeight = Math.Round(fontSize * 1.45)
        };

        AppendInlines(paragraph.Inlines, inlines, palette, fontSize, isInsideLink: false);

        var rtb = new RichTextBlock
        {
            FontSize = fontSize,
            FontWeight = fontWeight,
            Foreground = foreground,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            TextAlignment = alignment switch
            {
                MarkdownTableAlignment.Center => Microsoft.UI.Xaml.TextAlignment.Center,
                MarkdownTableAlignment.Right => Microsoft.UI.Xaml.TextAlignment.Right,
                _ => Microsoft.UI.Xaml.TextAlignment.Left
            }
        };
        rtb.Blocks.Add(paragraph);
        return rtb;
    }

    private static void AppendInlines(
        InlineCollection target,
        IReadOnlyList<MarkdownInline> source,
        ThemePalette palette,
        double baseFontSize,
        bool isInsideLink)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case MarkdownTextInline text:
                    target.Add(new Run { Text = text.Text });
                    break;

                case MarkdownLineBreakInline:
                    target.Add(new LineBreak());
                    break;

                case MarkdownCodeInline code:
                    var codeSpan = new Span
                    {
                        FontFamily = MonospaceFont,
                        FontSize = Math.Max(11, baseFontSize - 0.5),
                        Foreground = isInsideLink ? palette.LinkForeground : palette.InlineCodeForeground
                    };
                    codeSpan.Inlines.Add(new Run { Text = code.Code });
                    target.Add(codeSpan);
                    break;

                case MarkdownBoldInline bold:
                    var boldSpan = new Bold();
                    AppendInlines(boldSpan.Inlines, bold.Children, palette, baseFontSize, isInsideLink);
                    target.Add(boldSpan);
                    break;

                case MarkdownItalicInline italic:
                    var italicSpan = new Italic();
                    AppendInlines(italicSpan.Inlines, italic.Children, palette, baseFontSize, isInsideLink);
                    target.Add(italicSpan);
                    break;

                case MarkdownStrikethroughInline strike:
                    var strikeSpan = new Span
                    {
                        TextDecorations = TextDecorations.Strikethrough,
                        Foreground = isInsideLink ? palette.LinkForeground : palette.SecondaryText
                    };
                    AppendInlines(strikeSpan.Inlines, strike.Children, palette, baseFontSize, isInsideLink);
                    target.Add(strikeSpan);
                    break;

                case MarkdownLinkInline link:
                    if (!isInsideLink && IsSafeExternalHttpUrl(link.Url))
                    {
                        var hyperlink = new Hyperlink
                        {
                            Foreground = palette.LinkForeground,
                            UnderlineStyle = UnderlineStyle.Single
                        };
                        string capturedUrl = link.Url;
                        hyperlink.Click += (_, _) => NativeFileDialogs.OpenUrlOffThread(capturedUrl);
                        AppendInlines(hyperlink.Inlines, link.Label, palette, baseFontSize, isInsideLink: true);
                        target.Add(hyperlink);
                    }
                    else
                    {
                        var fallbackSpan = new Span { Foreground = palette.LinkForeground };
                        AppendInlines(fallbackSpan.Inlines, link.Label, palette, baseFontSize, isInsideLink: true);
                        target.Add(fallbackSpan);
                    }
                    break;
            }
        }
    }

    private static bool IsSafeExternalHttpUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        return Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static (Brush Accent, Brush Background, VaultSymbol Icon, string? Label) ResolveAlertStyle(
        MarkdownAlertKind? kind,
        ThemePalette palette)
    {
        return kind switch
        {
            MarkdownAlertKind.Note => (
                new SolidColorBrush(Color.FromArgb(255, 56, 189, 248)),
                new SolidColorBrush(Color.FromArgb(28, 56, 189, 248)),
                VaultSymbol.Info,
                "Note"),
            MarkdownAlertKind.Tip => (
                new SolidColorBrush(Color.FromArgb(255, 16, 185, 129)),
                new SolidColorBrush(Color.FromArgb(28, 16, 185, 129)),
                VaultSymbol.Flash,
                "Tip"),
            MarkdownAlertKind.Important => (
                new SolidColorBrush(Color.FromArgb(255, 167, 139, 250)),
                new SolidColorBrush(Color.FromArgb(28, 167, 139, 250)),
                VaultSymbol.Star,
                "Important"),
            MarkdownAlertKind.Warning => (
                new SolidColorBrush(Color.FromArgb(255, 245, 158, 11)),
                new SolidColorBrush(Color.FromArgb(28, 245, 158, 11)),
                VaultSymbol.Warning,
                "Warning"),
            MarkdownAlertKind.Caution => (
                new SolidColorBrush(Color.FromArgb(255, 239, 68, 68)),
                new SolidColorBrush(Color.FromArgb(28, 239, 68, 68)),
                VaultSymbol.Warning,
                "Caution"),
            _ => (palette.QuoteBorder, palette.QuoteBackground, VaultSymbol.Info, null)
        };
    }

    private sealed record ThemePalette(
        Brush PrimaryText,
        Brush SecondaryText,
        Brush MutedText,
        Brush LinkForeground,
        Brush InlineCodeForeground,
        Brush CodeBlockBackground,
        Brush CodeBlockBorder,
        Brush CodeBlockText,
        Brush DividerBrush,
        Brush QuoteBackground,
        Brush QuoteBorder,
        Brush TableHeaderBackground,
        Brush TableRowAltBackground,
        Brush TableBorder,
        Brush TaskCheckedFill,
        Brush TaskCheckedBorder)
    {
        public static ThemePalette ForTheme(ElementTheme theme)
        {
            if (theme == ElementTheme.Light)
            {
                return new ThemePalette(
                    PrimaryText: new SolidColorBrush(Color.FromArgb(255, 15, 23, 42)),
                    SecondaryText: new SolidColorBrush(Color.FromArgb(255, 71, 85, 105)),
                    MutedText: new SolidColorBrush(Color.FromArgb(255, 100, 116, 139)),
                    LinkForeground: new SolidColorBrush(Color.FromArgb(255, 2, 132, 199)),
                    InlineCodeForeground: new SolidColorBrush(Color.FromArgb(255, 3, 105, 161)),
                    CodeBlockBackground: new SolidColorBrush(Color.FromArgb(18, 15, 23, 42)),
                    CodeBlockBorder: new SolidColorBrush(Color.FromArgb(38, 15, 23, 42)),
                    CodeBlockText: new SolidColorBrush(Color.FromArgb(255, 30, 41, 59)),
                    DividerBrush: new SolidColorBrush(Color.FromArgb(40, 15, 23, 42)),
                    QuoteBackground: new SolidColorBrush(Color.FromArgb(16, 15, 23, 42)),
                    QuoteBorder: new SolidColorBrush(Color.FromArgb(110, 100, 116, 139)),
                    TableHeaderBackground: new SolidColorBrush(Color.FromArgb(24, 15, 23, 42)),
                    TableRowAltBackground: new SolidColorBrush(Color.FromArgb(10, 15, 23, 42)),
                    TableBorder: new SolidColorBrush(Color.FromArgb(38, 15, 23, 42)),
                    TaskCheckedFill: new SolidColorBrush(Color.FromArgb(36, 5, 150, 105)),
                    TaskCheckedBorder: new SolidColorBrush(Color.FromArgb(255, 5, 150, 105)));
            }

            return new ThemePalette(
                PrimaryText: new SolidColorBrush(Color.FromArgb(255, 248, 250, 252)),
                SecondaryText: new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)),
                MutedText: new SolidColorBrush(Color.FromArgb(255, 100, 116, 139)),
                LinkForeground: new SolidColorBrush(Color.FromArgb(255, 56, 189, 248)),
                InlineCodeForeground: new SolidColorBrush(Color.FromArgb(255, 125, 211, 252)),
                CodeBlockBackground: new SolidColorBrush(Color.FromArgb(155, 9, 13, 22)),
                CodeBlockBorder: new SolidColorBrush(Color.FromArgb(51, 148, 163, 184)),
                CodeBlockText: new SolidColorBrush(Color.FromArgb(255, 226, 232, 240)),
                DividerBrush: new SolidColorBrush(Color.FromArgb(51, 148, 163, 184)),
                QuoteBackground: new SolidColorBrush(Color.FromArgb(42, 30, 41, 59)),
                QuoteBorder: new SolidColorBrush(Color.FromArgb(110, 148, 163, 184)),
                TableHeaderBackground: new SolidColorBrush(Color.FromArgb(72, 30, 41, 59)),
                TableRowAltBackground: new SolidColorBrush(Color.FromArgb(28, 30, 41, 59)),
                TableBorder: new SolidColorBrush(Color.FromArgb(51, 148, 163, 184)),
                TaskCheckedFill: new SolidColorBrush(Color.FromArgb(45, 16, 185, 129)),
                TaskCheckedBorder: new SolidColorBrush(Color.FromArgb(255, 16, 185, 129)));
        }
    }
}
