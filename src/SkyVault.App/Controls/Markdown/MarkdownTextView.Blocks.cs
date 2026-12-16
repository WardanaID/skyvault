using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.Core.Markdown;
using Windows.UI;
using Windows.UI.Text;

namespace SkyVault.App.Controls;

public sealed partial class MarkdownTextView
{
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
}
