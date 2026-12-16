using System.Text.RegularExpressions;

namespace SkyVault.Core.Markdown;

/// <summary>
/// Zero-dependency GitHub-Flavored Markdown (GFM) parser tailored for release notes and changelogs.
/// Supports headings, bold/italic/strikethrough, inline code, fenced code blocks, lists (ordered,
/// unordered, nested, task checkboxes), blockquotes, GitHub alerts, tables, thematic breaks,
/// markdown links, and bare URL autolinks.
/// </summary>
public static partial class MarkdownParser
{
    [GeneratedRegex(@"<!--[\s\S]*?-->", RegexOptions.Compiled)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AlertHeaderRegex();

    [GeneratedRegex(@"^\[([ xX])\]\s+(.*)$", RegexOptions.Compiled)]
    private static partial Regex TaskCheckboxRegex();

    public static IReadOnlyList<MarkdownBlock> Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return Array.Empty<MarkdownBlock>();
        }

        string cleaned = HtmlCommentRegex().Replace(markdown, string.Empty);
        string normalized = cleaned.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] rawLines = normalized.Split('\n');

        return ParseBlocks(rawLines, 0, rawLines.Length);
    }

    private static List<MarkdownBlock> ParseBlocks(IReadOnlyList<string> lines, int start, int end)
    {
        var blocks = new List<MarkdownBlock>();
        int i = start;

        while (i < end)
        {
            string line = lines[i];

            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            // 1. Fenced Code Block (``` or ~~~)
            if (TryMatchCodeFenceOpen(line, out char fenceChar, out int fenceLen, out string? lang))
            {
                i++;
                var codeLines = new List<string>();
                while (i < end)
                {
                    if (IsCodeFenceClose(lines[i], fenceChar, fenceLen))
                    {
                        i++;
                        break;
                    }
                    codeLines.Add(lines[i]);
                    i++;
                }

                blocks.Add(new MarkdownCodeBlock(string.Join('\n', codeLines), lang));
                continue;
            }

            // 2. ATX Heading (# .. ######)
            if (TryMatchAtxHeading(line, out int headingLevel, out string headingText))
            {
                blocks.Add(new MarkdownHeadingBlock(headingLevel, ParseInlines(headingText)));
                i++;
                continue;
            }

            // 3. Thematic Break / Horizontal Rule (---, ***, ___)
            if (IsThematicBreak(line))
            {
                blocks.Add(new MarkdownThematicBreakBlock());
                i++;
                continue;
            }

            // 4. Blockquote / GitHub Alert (> ...)
            if (TryStripBlockquotePrefix(line, out _))
            {
                var quoteLines = new List<string>();
                while (i < end && TryStripBlockquotePrefix(lines[i], out string stripped))
                {
                    quoteLines.Add(stripped);
                    i++;
                }

                MarkdownAlertKind? alertKind = null;
                if (quoteLines.Count > 0)
                {
                    var alertMatch = AlertHeaderRegex().Match(quoteLines[0].Trim());
                    if (alertMatch.Success)
                    {
                        alertKind = ParseAlertKind(alertMatch.Groups[1].Value);
                        string remainder = alertMatch.Groups[2].Value;
                        if (string.IsNullOrWhiteSpace(remainder))
                        {
                            quoteLines.RemoveAt(0);
                        }
                        else
                        {
                            quoteLines[0] = remainder;
                        }
                    }
                }

                var innerBlocks = ParseBlocks(quoteLines, 0, quoteLines.Count);
                blocks.Add(new MarkdownQuoteBlock(alertKind, innerBlocks));
                continue;
            }

            // 5. GFM Table
            if (i + 1 < end &&
                line.Contains('|') &&
                TryParseTableDelimiterRow(lines[i + 1], out var alignments))
            {
                var headerCells = SplitTableRow(line);
                if (headerCells.Count > 0 && headerCells.Count == alignments.Count)
                {
                    var parsedHeaders = headerCells
                        .Select(c => (IReadOnlyList<MarkdownInline>)ParseInlines(c))
                        .ToList();

                    i += 2;
                    var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownInline>>>();
                    while (i < end && !string.IsNullOrWhiteSpace(lines[i]) && lines[i].Contains('|'))
                    {
                        if (TryMatchCodeFenceOpen(lines[i], out _, out _, out _) ||
                            TryMatchAtxHeading(lines[i], out _, out _) ||
                            IsThematicBreak(lines[i]))
                        {
                            break;
                        }

                        var rawCells = SplitTableRow(lines[i]);
                        var rowInlines = new List<IReadOnlyList<MarkdownInline>>(alignments.Count);
                        for (int col = 0; col < alignments.Count; col++)
                        {
                            string cellText = col < rawCells.Count ? rawCells[col] : string.Empty;
                            rowInlines.Add(ParseInlines(cellText));
                        }
                        rows.Add(rowInlines);
                        i++;
                    }

                    blocks.Add(new MarkdownTableBlock(parsedHeaders, alignments, rows));
                    continue;
                }
            }

            // 6. Ordered / Unordered / Task List
            if (TryMatchListMarker(line, out int baseIndent, out bool isOrdered, out _, out _))
            {
                var (listBlock, nextIdx) = ParseList(lines, i, end, baseIndent, isOrdered);
                blocks.Add(listBlock);
                i = nextIdx;
                continue;
            }

            // 7. Setext Heading (single line followed by === or ---)
            if (i + 1 < end && TryMatchSetextUnderline(lines[i + 1], out int setextLevel))
            {
                blocks.Add(new MarkdownHeadingBlock(setextLevel, ParseInlines(line.Trim())));
                i += 2;
                continue;
            }

            // 8. Paragraph
            var paraLines = new List<string> { line.TrimEnd() };
            i++;
            while (i < end)
            {
                string next = lines[i];
                if (string.IsNullOrWhiteSpace(next))
                {
                    break;
                }

                if (TryMatchCodeFenceOpen(next, out _, out _, out _) ||
                    TryMatchAtxHeading(next, out _, out _) ||
                    IsThematicBreak(next) ||
                    TryStripBlockquotePrefix(next, out _) ||
                    TryMatchListMarker(next, out _, out _, out _, out _) ||
                    (i + 1 < end && next.Contains('|') && TryParseTableDelimiterRow(lines[i + 1], out _)))
                {
                    break;
                }

                if (TryMatchSetextUnderline(next, out int trailingSetextLevel) && paraLines.Count == 1)
                {
                    blocks.Add(new MarkdownHeadingBlock(trailingSetextLevel, ParseInlines(paraLines[0].Trim())));
                    paraLines.Clear();
                    i++;
                    break;
                }

                paraLines.Add(next.TrimEnd());
                i++;
            }

            if (paraLines.Count > 0)
            {
                string joined = string.Join('\n', paraLines);
                blocks.Add(new MarkdownParagraphBlock(ParseInlines(joined)));
            }
        }

        return blocks;
    }

    private static (MarkdownListBlock Block, int NextIndex) ParseList(
        IReadOnlyList<string> lines,
        int start,
        int end,
        int baseIndent,
        bool listIsOrdered)
    {
        var items = new List<MarkdownListItem>();
        int i = start;

        while (i < end)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                // Peek ahead to see if another sibling item continues after a single blank line
                int peek = i + 1;
                while (peek < end && string.IsNullOrWhiteSpace(lines[peek]))
                {
                    peek++;
                }

                if (peek < end &&
                    TryMatchListMarker(lines[peek], out int peekIndent, out bool peekOrdered, out _, out _) &&
                    peekIndent >= baseIndent &&
                    peekIndent < baseIndent + 2 &&
                    peekOrdered == listIsOrdered)
                {
                    i = peek;
                }
                else
                {
                    break;
                }
            }

            if (!TryMatchListMarker(lines[i], out int itemIndent, out bool itemOrdered, out int itemNumber, out string itemRest))
            {
                break;
            }

            if (itemIndent < baseIndent || itemIndent >= baseIndent + 2 || itemOrdered != listIsOrdered)
            {
                break;
            }

            bool? taskChecked = null;
            var taskMatch = TaskCheckboxRegex().Match(itemRest);
            if (taskMatch.Success)
            {
                char flag = taskMatch.Groups[1].Value[0];
                taskChecked = flag is 'x' or 'X';
                itemRest = taskMatch.Groups[2].Value;
            }

            var primaryTextLines = new List<string> { itemRest.TrimEnd() };
            var childRawLines = new List<string>();
            bool collectingChildBlocks = false;
            i++;

            while (i < end)
            {
                string subLine = lines[i];
                if (string.IsNullOrWhiteSpace(subLine))
                {
                    int peek = i + 1;
                    if (peek < end && !string.IsNullOrWhiteSpace(lines[peek]) && CountLeadingIndent(lines[peek]) >= baseIndent + 2)
                    {
                        collectingChildBlocks = true;
                        childRawLines.Add(string.Empty);
                        i++;
                        continue;
                    }
                    break;
                }

                int subIndent = CountLeadingIndent(subLine);
                if (subIndent < baseIndent + 2)
                {
                    break;
                }

                string dedented = StripLeadingIndent(subLine, baseIndent + 2);
                if (!collectingChildBlocks &&
                    (TryMatchListMarker(subLine, out _, out _, out _, out _) ||
                     TryMatchCodeFenceOpen(dedented, out _, out _, out _) ||
                     TryStripBlockquotePrefix(dedented, out _)))
                {
                    collectingChildBlocks = true;
                }

                if (collectingChildBlocks)
                {
                    childRawLines.Add(dedented);
                }
                else
                {
                    primaryTextLines.Add(dedented.TrimEnd());
                }

                i++;
            }

            var inlines = ParseInlines(string.Join('\n', primaryTextLines));
            var subBlocks = childRawLines.Count > 0
                ? ParseBlocks(childRawLines, 0, childRawLines.Count)
                : (IReadOnlyList<MarkdownBlock>)Array.Empty<MarkdownBlock>();

            items.Add(new MarkdownListItem(itemNumber, taskChecked, inlines, subBlocks));
        }

        return (new MarkdownListBlock(listIsOrdered, items), i);
    }
}
