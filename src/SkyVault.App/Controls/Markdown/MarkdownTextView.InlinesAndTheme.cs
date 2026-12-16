using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Helpers;
using SkyVault.Core.Markdown;
using Windows.UI;
using Windows.UI.Text;

namespace SkyVault.App.Controls;

public sealed partial class MarkdownTextView
{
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
