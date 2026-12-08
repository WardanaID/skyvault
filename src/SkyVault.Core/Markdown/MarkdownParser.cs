using System.Text;
using System.Text.RegularExpressions;

namespace SkyVault.Core.Markdown;

public enum MarkdownAlertKind
{
    Note,
    Tip,
    Important,
    Warning,
    Caution
}

public enum MarkdownTableAlignment
{
    Left,
    Center,
    Right
}

public abstract record MarkdownBlock;

public sealed record MarkdownHeadingBlock(
    int Level,
    IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownParagraphBlock(
    IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownCodeBlock(
    string Code,
    string? Language) : MarkdownBlock;

public sealed record MarkdownQuoteBlock(
    MarkdownAlertKind? AlertKind,
    IReadOnlyList<MarkdownBlock> Blocks) : MarkdownBlock;

public sealed record MarkdownListBlock(
    bool IsOrdered,
    IReadOnlyList<MarkdownListItem> Items) : MarkdownBlock;

public sealed record MarkdownListItem(
    int Number,
    bool? TaskChecked,
    IReadOnlyList<MarkdownInline> Inlines,
    IReadOnlyList<MarkdownBlock> SubBlocks);

public sealed record MarkdownTableBlock(
    IReadOnlyList<IReadOnlyList<MarkdownInline>> Headers,
    IReadOnlyList<MarkdownTableAlignment> Alignments,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownInline>>> Rows) : MarkdownBlock;

public sealed record MarkdownThematicBreakBlock() : MarkdownBlock;

public abstract record MarkdownInline;

public sealed record MarkdownTextInline(string Text) : MarkdownInline;

public sealed record MarkdownLineBreakInline() : MarkdownInline;

public sealed record MarkdownCodeInline(string Code) : MarkdownInline;

public sealed record MarkdownBoldInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownItalicInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownStrikethroughInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record MarkdownLinkInline(
    IReadOnlyList<MarkdownInline> Label,
    string Url) : MarkdownInline;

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

    public static IReadOnlyList<MarkdownInline> ParseInlines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<MarkdownInline>();
        }

        var result = new List<MarkdownInline>();
        var plainBuf = new StringBuilder();
        int pos = 0;

        void FlushPlain()
        {
            if (plainBuf.Length > 0)
            {
                result.Add(new MarkdownTextInline(plainBuf.ToString()));
                plainBuf.Clear();
            }
        }

        while (pos < text.Length)
        {
            char ch = text[pos];

            // 1. Line break
            if (ch == '\n')
            {
                // Trim trailing two-space hard-break marker if present
                while (plainBuf.Length > 0 && plainBuf[^1] == ' ')
                {
                    plainBuf.Length--;
                }
                FlushPlain();
                result.Add(new MarkdownLineBreakInline());
                pos++;
                continue;
            }

            // 2. Backslash escape
            if (ch == '\\')
            {
                if (pos + 1 < text.Length)
                {
                    char nextCh = text[pos + 1];
                    if (nextCh == '\n')
                    {
                        FlushPlain();
                        result.Add(new MarkdownLineBreakInline());
                        pos += 2;
                        continue;
                    }

                    if (IsAsciiPunctuation(nextCh))
                    {
                        plainBuf.Append(nextCh);
                        pos += 2;
                        continue;
                    }
                }

                plainBuf.Append('\\');
                pos++;
                continue;
            }

            // 3. Inline HTML (<br>, <kbd>, <https://...>)
            if (ch == '<')
            {
                if (TryMatchHtmlBreak(text, pos, out int afterBr))
                {
                    FlushPlain();
                    result.Add(new MarkdownLineBreakInline());
                    pos = afterBr;
                    continue;
                }

                if (TryMatchKbdTag(text, pos, out string kbdContent, out int afterKbd))
                {
                    FlushPlain();
                    result.Add(new MarkdownCodeInline(kbdContent));
                    pos = afterKbd;
                    continue;
                }

                if (TryMatchAngleAutolink(text, pos, out string angleUrl, out int afterAngle))
                {
                    FlushPlain();
                    result.Add(new MarkdownLinkInline([new MarkdownTextInline(angleUrl)], angleUrl));
                    pos = afterAngle;
                    continue;
                }
            }

            // 4. Inline code span (`...`)
            if (ch == '`')
            {
                int tickCount = CountRun(text, pos, '`');
                int closeIdx = FindClosingBackticks(text, pos + tickCount, tickCount);
                if (closeIdx >= 0)
                {
                    string code = text[(pos + tickCount)..closeIdx].Replace('\n', ' ');
                    if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && !string.IsNullOrWhiteSpace(code))
                    {
                        code = code[1..^1];
                    }

                    FlushPlain();
                    result.Add(new MarkdownCodeInline(code));
                    pos = closeIdx + tickCount;
                    continue;
                }

                plainBuf.Append('`', tickCount);
                pos += tickCount;
                continue;
            }

            // 5. Markdown Link [label](url) or Image ![alt](url)
            if (ch == '[' || (ch == '!' && pos + 1 < text.Length && text[pos + 1] == '['))
            {
                bool isImage = ch == '!';
                int openBracket = isImage ? pos + 1 : pos;
                int closeBracket = FindMatchingSquareBracket(text, openBracket);
                if (closeBracket > openBracket &&
                    closeBracket + 1 < text.Length &&
                    text[closeBracket + 1] == '(' &&
                    TryParseLinkDestination(text, closeBracket + 1, out string linkUrl, out int afterParen))
                {
                    string rawLabel = text[(openBracket + 1)..closeBracket];
                    FlushPlain();

                    if (isImage)
                    {
                        string altLabel = string.IsNullOrWhiteSpace(rawLabel) ? linkUrl : rawLabel.Trim();
                        result.Add(new MarkdownLinkInline([new MarkdownTextInline(altLabel)], linkUrl));
                    }
                    else
                    {
                        var labelInlines = ParseInlines(rawLabel);
                        if (labelInlines.Count == 0)
                        {
                            labelInlines = [new MarkdownTextInline(linkUrl)];
                        }
                        result.Add(new MarkdownLinkInline(labelInlines, linkUrl));
                    }

                    pos = afterParen;
                    continue;
                }
            }

            // 6. Strikethrough (~~text~~)
            if (ch == '~' && pos + 1 < text.Length && text[pos + 1] == '~')
            {
                int tildeRun = CountRun(text, pos, '~');
                if (tildeRun == 2 && pos + 2 < text.Length && !char.IsWhiteSpace(text[pos + 2]))
                {
                    int closeTilde = FindClosingStrikethrough(text, pos + 2);
                    if (closeTilde > pos + 2)
                    {
                        FlushPlain();
                        string inner = text[(pos + 2)..closeTilde];
                        result.Add(new MarkdownStrikethroughInline(ParseInlines(inner)));
                        pos = closeTilde + 2;
                        continue;
                    }
                }

                plainBuf.Append('~', tildeRun);
                pos += tildeRun;
                continue;
            }

            // 7. Bold / Italic (*, **, ***, _, __, ___)
            if (ch is '*' or '_')
            {
                int runLen = CountRun(text, pos, ch);

                // CommonMark intraword underscore protection (e.g. SkyVault_Setup_win_x64.exe)
                bool blockedOpen = ch == '_' && pos > 0 && IsWordChar(text[pos - 1]);
                if (!blockedOpen)
                {
                    int tryMax = Math.Min(3, runLen);
                    bool matched = false;

                    for (int len = tryMax; len >= 1; len--)
                    {
                        int contentStart = pos + len;
                        if (contentStart >= text.Length || char.IsWhiteSpace(text[contentStart]))
                        {
                            continue;
                        }

                        int closePos = FindClosingEmphasis(text, contentStart, ch, len);
                        if (closePos > contentStart)
                        {
                            FlushPlain();
                            string inner = text[contentStart..closePos];
                            var parsedInner = ParseInlines(inner);

                            if (len == 3)
                            {
                                result.Add(new MarkdownBoldInline([new MarkdownItalicInline(parsedInner)]));
                            }
                            else if (len == 2)
                            {
                                result.Add(new MarkdownBoldInline(parsedInner));
                            }
                            else
                            {
                                result.Add(new MarkdownItalicInline(parsedInner));
                            }

                            pos = closePos + len;
                            matched = true;
                            break;
                        }
                    }

                    if (matched)
                    {
                        continue;
                    }
                }

                plainBuf.Append(ch, runLen);
                pos += runLen;
                continue;
            }

            // 8. GFM Bare URL Autolink (https://... or http://...)
            if ((ch is 'h' or 'H') &&
                (pos == 0 || !IsWordChar(text[pos - 1])) &&
                TryMatchBareHttpUrl(text, pos, out string bareUrl))
            {
                FlushPlain();
                result.Add(new MarkdownLinkInline([new MarkdownTextInline(bareUrl)], bareUrl));
                pos += bareUrl.Length;
                continue;
            }

            plainBuf.Append(ch);
            pos++;
        }

        FlushPlain();
        return result;
    }

    private static bool TryMatchCodeFenceOpen(string line, out char fenceChar, out int fenceLen, out string? language)
    {
        fenceChar = '\0';
        fenceLen = 0;
        language = null;

        int idx = SkipUpToThreeSpaces(line);
        if (idx >= line.Length || (line[idx] != '`' && line[idx] != '~'))
        {
            return false;
        }

        char ch = line[idx];
        int count = CountRun(line, idx, ch);
        if (count < 3)
        {
            return false;
        }

        string info = line[(idx + count)..].Trim();
        if (ch == '`' && info.Contains('`'))
        {
            return false;
        }

        fenceChar = ch;
        fenceLen = count;
        if (!string.IsNullOrEmpty(info))
        {
            int spaceIdx = info.IndexOfAny([' ', '\t']);
            language = spaceIdx > 0 ? info[..spaceIdx] : info;
        }
        return true;
    }

    private static bool IsCodeFenceClose(string line, char fenceChar, int minFenceLen)
    {
        int idx = SkipUpToThreeSpaces(line);
        if (idx >= line.Length || line[idx] != fenceChar)
        {
            return false;
        }

        int count = CountRun(line, idx, fenceChar);
        if (count < minFenceLen)
        {
            return false;
        }

        for (int k = idx + count; k < line.Length; k++)
        {
            if (!char.IsWhiteSpace(line[k]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryMatchAtxHeading(string line, out int level, out string content)
    {
        level = 0;
        content = string.Empty;

        int idx = SkipUpToThreeSpaces(line);
        if (idx >= line.Length || line[idx] != '#')
        {
            return false;
        }

        int hashes = CountRun(line, idx, '#');
        if (hashes is < 1 or > 6)
        {
            return false;
        }

        int afterHashes = idx + hashes;
        if (afterHashes < line.Length && !char.IsWhiteSpace(line[afterHashes]))
        {
            return false;
        }

        string raw = line[afterHashes..].Trim();
        // Strip optional closing ATX hashes (e.g. "## Title ##")
        int end = raw.Length;
        while (end > 0 && raw[end - 1] == '#')
        {
            end--;
        }
        if (end == 0 || (end < raw.Length && char.IsWhiteSpace(raw[end - 1])))
        {
            raw = raw[..end].TrimEnd();
        }

        level = hashes;
        content = raw;
        return true;
    }

    private static bool TryMatchSetextUnderline(string line, out int level)
    {
        level = 0;
        int idx = SkipUpToThreeSpaces(line);
        if (idx >= line.Length)
        {
            return false;
        }

        char ch = line[idx];
        if (ch != '=' && ch != '-')
        {
            return false;
        }

        int count = CountRun(line, idx, ch);
        if ((ch == '=' && count < 2) || (ch == '-' && count < 3))
        {
            return false;
        }

        for (int k = idx + count; k < line.Length; k++)
        {
            if (!char.IsWhiteSpace(line[k]))
            {
                return false;
            }
        }

        level = ch == '=' ? 1 : 2;
        return true;
    }

    private static bool IsThematicBreak(string line)
    {
        int idx = SkipUpToThreeSpaces(line);
        if (idx >= line.Length)
        {
            return false;
        }

        char marker = line[idx];
        if (marker is not ('-' or '*' or '_'))
        {
            return false;
        }

        int count = 0;
        for (int k = idx; k < line.Length; k++)
        {
            char c = line[k];
            if (c == marker)
            {
                count++;
            }
            else if (c is not (' ' or '\t'))
            {
                return false;
            }
        }

        return count >= 3;
    }

    private static bool TryStripBlockquotePrefix(string line, out string stripped)
    {
        stripped = string.Empty;
        int idx = SkipUpToThreeSpaces(line);
        if (idx >= line.Length || line[idx] != '>')
        {
            return false;
        }

        idx++;
        if (idx < line.Length && line[idx] == ' ')
        {
            idx++;
        }

        stripped = line[idx..];
        return true;
    }

    private static MarkdownAlertKind? ParseAlertKind(string token) => token.ToUpperInvariant() switch
    {
        "NOTE" => MarkdownAlertKind.Note,
        "TIP" => MarkdownAlertKind.Tip,
        "IMPORTANT" => MarkdownAlertKind.Important,
        "WARNING" => MarkdownAlertKind.Warning,
        "CAUTION" => MarkdownAlertKind.Caution,
        _ => null
    };

    private static bool TryMatchListMarker(
        string line,
        out int indent,
        out bool isOrdered,
        out int orderNumber,
        out string rest)
    {
        indent = 0;
        isOrdered = false;
        orderNumber = 1;
        rest = string.Empty;

        if (IsThematicBreak(line))
        {
            return false;
        }

        int idx = 0;
        while (idx < line.Length)
        {
            if (line[idx] == ' ')
            {
                indent++;
                idx++;
            }
            else if (line[idx] == '\t')
            {
                indent += 4;
                idx++;
            }
            else
            {
                break;
            }
        }

        if (idx >= line.Length)
        {
            return false;
        }

        char c = line[idx];
        if (c is '-' or '*' or '+')
        {
            if (idx + 1 < line.Length && line[idx + 1] is ' ' or '\t')
            {
                isOrdered = false;
                rest = line[(idx + 2)..];
                return true;
            }
            return false;
        }

        if (char.IsAsciiDigit(c))
        {
            int numStart = idx;
            while (idx < line.Length && char.IsAsciiDigit(line[idx]) && (idx - numStart) < 9)
            {
                idx++;
            }

            if (idx < line.Length && line[idx] is '.' or ')' &&
                idx + 1 < line.Length && line[idx + 1] is ' ' or '\t')
            {
                if (int.TryParse(line[numStart..idx], out int parsedNum))
                {
                    isOrdered = true;
                    orderNumber = parsedNum;
                    rest = line[(idx + 2)..];
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParseTableDelimiterRow(string line, out List<MarkdownTableAlignment> alignments)
    {
        alignments = new List<MarkdownTableAlignment>();
        if (!line.Contains('|') || !line.Contains('-'))
        {
            return false;
        }

        var cells = SplitTableRow(line);
        if (cells.Count == 0)
        {
            return false;
        }

        foreach (string rawCell in cells)
        {
            string cell = rawCell.Trim();
            if (cell.Length == 0)
            {
                return false;
            }

            bool leftColon = cell.StartsWith(':');
            bool rightColon = cell.EndsWith(':');
            string core = cell.Trim(':');

            if (core.Length < 3 || core.Any(c => c != '-'))
            {
                return false;
            }

            if (leftColon && rightColon)
            {
                alignments.Add(MarkdownTableAlignment.Center);
            }
            else if (rightColon)
            {
                alignments.Add(MarkdownTableAlignment.Right);
            }
            else
            {
                alignments.Add(MarkdownTableAlignment.Left);
            }
        }

        return true;
    }

    private static List<string> SplitTableRow(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }
        if (trimmed.EndsWith('|') && !trimmed.EndsWith(@"\|", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1];
        }

        var cells = new List<string>();
        var buf = new StringBuilder();
        bool inCode = false;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|')
            {
                buf.Append('|');
                i++;
                continue;
            }

            if (c == '`')
            {
                inCode = !inCode;
                buf.Append(c);
                continue;
            }

            if (c == '|' && !inCode)
            {
                cells.Add(buf.ToString().Trim());
                buf.Clear();
                continue;
            }

            buf.Append(c);
        }

        cells.Add(buf.ToString().Trim());
        return cells;
    }

    private static int CountLeadingIndent(string line)
    {
        int indent = 0;
        foreach (char c in line)
        {
            if (c == ' ') indent++;
            else if (c == '\t') indent += 4;
            else break;
        }
        return indent;
    }

    private static string StripLeadingIndent(string line, int spacesToStrip)
    {
        int stripped = 0;
        int idx = 0;
        while (idx < line.Length && stripped < spacesToStrip)
        {
            if (line[idx] == ' ')
            {
                stripped++;
                idx++;
            }
            else if (line[idx] == '\t')
            {
                stripped += 4;
                idx++;
            }
            else
            {
                break;
            }
        }
        return line[idx..];
    }

    private static int SkipUpToThreeSpaces(string line)
    {
        int idx = 0;
        while (idx < line.Length && idx < 3 && line[idx] == ' ')
        {
            idx++;
        }
        return idx;
    }

    private static int CountRun(string text, int start, char target)
    {
        int count = 0;
        while (start + count < text.Length && text[start + count] == target)
        {
            count++;
        }
        return count;
    }

    private static int FindClosingBackticks(string text, int start, int tickCount)
    {
        int i = start;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                int run = CountRun(text, i, '`');
                if (run == tickCount)
                {
                    return i;
                }
                i += run;
            }
            else
            {
                i++;
            }
        }
        return -1;
    }

    private static int FindMatchingSquareBracket(string text, int openIdx)
    {
        int depth = 0;
        int i = openIdx;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int ticks = CountRun(text, i, '`');
                int closeTicks = FindClosingBackticks(text, i + ticks, ticks);
                if (closeTicks >= 0)
                {
                    i = closeTicks + ticks;
                    continue;
                }
                i += ticks;
                continue;
            }

            if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }

            i++;
        }
        return -1;
    }

    private static bool TryParseLinkDestination(string text, int openParenIdx, out string url, out int afterCloseParen)
    {
        url = string.Empty;
        afterCloseParen = -1;

        int i = openParenIdx + 1;
        while (i < text.Length && char.IsWhiteSpace(text[i]) && text[i] != '\n')
        {
            i++;
        }

        if (i >= text.Length)
        {
            return false;
        }

        if (text[i] == '<')
        {
            int closeAngle = text.IndexOf('>', i + 1);
            if (closeAngle < 0 || text[i..closeAngle].Contains('\n'))
            {
                return false;
            }
            url = text[(i + 1)..closeAngle].Trim();
            i = closeAngle + 1;
        }
        else
        {
            var urlBuf = new StringBuilder();
            int parenDepth = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '\n')
                {
                    return false;
                }
                if (char.IsWhiteSpace(c))
                {
                    break;
                }
                if (c == '\\' && i + 1 < text.Length && IsAsciiPunctuation(text[i + 1]))
                {
                    urlBuf.Append(text[i + 1]);
                    i += 2;
                    continue;
                }
                if (c == '(')
                {
                    parenDepth++;
                    urlBuf.Append(c);
                    i++;
                    continue;
                }
                if (c == ')')
                {
                    if (parenDepth > 0)
                    {
                        parenDepth--;
                        urlBuf.Append(c);
                        i++;
                        continue;
                    }
                    break;
                }
                urlBuf.Append(c);
                i++;
            }
            url = urlBuf.ToString();
        }

        // Skip optional whitespace and optional title ("..." or '...')
        while (i < text.Length && text[i] is ' ' or '\t')
        {
            i++;
        }

        if (i < text.Length && text[i] is '"' or '\'')
        {
            char quote = text[i];
            i++;
            while (i < text.Length && text[i] != quote)
            {
                if (text[i] == '\n')
                {
                    return false;
                }
                if (text[i] == '\\' && i + 1 < text.Length)
                {
                    i += 2;
                    continue;
                }
                i++;
            }
            if (i >= text.Length || text[i] != quote)
            {
                return false;
            }
            i++;
            while (i < text.Length && text[i] is ' ' or '\t')
            {
                i++;
            }
        }

        if (i < text.Length && text[i] == ')' && !string.IsNullOrWhiteSpace(url))
        {
            afterCloseParen = i + 1;
            return true;
        }

        return false;
    }

    private static int FindClosingStrikethrough(string text, int start)
    {
        int i = start;
        while (i + 1 < text.Length)
        {
            char c = text[i];
            if (c == '\\')
            {
                i += 2;
                continue;
            }
            if (c == '`')
            {
                int ticks = CountRun(text, i, '`');
                int close = FindClosingBackticks(text, i + ticks, ticks);
                i = close >= 0 ? close + ticks : i + ticks;
                continue;
            }
            if (c == '~')
            {
                int run = CountRun(text, i, '~');
                if (run == 2 && !char.IsWhiteSpace(text[i - 1]))
                {
                    return i;
                }
                i += run;
                continue;
            }
            i++;
        }
        return -1;
    }

    private static int FindClosingEmphasis(string text, int start, char delim, int len)
    {
        int i = start;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int ticks = CountRun(text, i, '`');
                int close = FindClosingBackticks(text, i + ticks, ticks);
                i = close >= 0 ? close + ticks : i + ticks;
                continue;
            }

            if (c == '[')
            {
                int closeBracket = FindMatchingSquareBracket(text, i);
                if (closeBracket > i &&
                    closeBracket + 1 < text.Length &&
                    text[closeBracket + 1] == '(' &&
                    TryParseLinkDestination(text, closeBracket + 1, out _, out int afterParen))
                {
                    i = afterParen;
                    continue;
                }
            }

            if (c == delim)
            {
                int run = CountRun(text, i, delim);
                if (run >= len && !char.IsWhiteSpace(text[i - 1]))
                {
                    // Do not let single-emphasis (*) steal an inner double-emphasis (**) opener
                    if (len == 1 && run == 2)
                    {
                        i += 2;
                        continue;
                    }

                    int closePos = i + (run - len);
                    bool blockedClose = delim == '_' &&
                                        closePos + len < text.Length &&
                                        IsWordChar(text[closePos + len]);
                    if (!blockedClose)
                    {
                        return closePos;
                    }
                }
                i += run;
                continue;
            }

            i++;
        }
        return -1;
    }

    private static bool TryMatchHtmlBreak(string text, int pos, out int afterTag)
    {
        afterTag = -1;
        ReadOnlySpan<char> rem = text.AsSpan(pos);
        if (!rem.StartsWith("<br", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int i = pos + 3;
        while (i < text.Length && text[i] is ' ' or '\t')
        {
            i++;
        }
        if (i < text.Length && text[i] == '/')
        {
            i++;
            while (i < text.Length && text[i] is ' ' or '\t')
            {
                i++;
            }
        }
        if (i < text.Length && text[i] == '>')
        {
            afterTag = i + 1;
            return true;
        }
        return false;
    }

    private static bool TryMatchKbdTag(string text, int pos, out string content, out int afterTag)
    {
        content = string.Empty;
        afterTag = -1;
        if (!text.AsSpan(pos).StartsWith("<kbd>", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int closeIdx = text.IndexOf("</kbd>", pos + 5, StringComparison.OrdinalIgnoreCase);
        if (closeIdx <= pos + 5)
        {
            return false;
        }

        string inner = text[(pos + 5)..closeIdx];
        if (inner.Contains('\n') || inner.Length > 40)
        {
            return false;
        }

        content = inner.Trim();
        afterTag = closeIdx + 6;
        return !string.IsNullOrEmpty(content);
    }

    private static bool TryMatchAngleAutolink(string text, int pos, out string url, out int afterAngle)
    {
        url = string.Empty;
        afterAngle = -1;

        ReadOnlySpan<char> rem = text.AsSpan(pos);
        if (!rem.StartsWith("<https://", StringComparison.OrdinalIgnoreCase) &&
            !rem.StartsWith("<http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int close = text.IndexOf('>', pos + 1);
        if (close < 0)
        {
            return false;
        }

        string candidate = text[(pos + 1)..close];
        if (candidate.Any(char.IsWhiteSpace))
        {
            return false;
        }

        url = candidate;
        afterAngle = close + 1;
        return true;
    }

    private static bool TryMatchBareHttpUrl(string text, int pos, out string url)
    {
        url = string.Empty;
        ReadOnlySpan<char> rem = text.AsSpan(pos);
        int schemeLen;
        if (rem.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            schemeLen = 8;
        }
        else if (rem.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            schemeLen = 7;
        }
        else
        {
            return false;
        }

        int end = pos + schemeLen;
        while (end < text.Length)
        {
            char c = text[end];
            if (char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '`')
            {
                break;
            }
            end++;
        }

        if (end <= pos + schemeLen)
        {
            return false;
        }

        string candidate = text[pos..end];

        // Trim GFM trailing punctuation without breaking balanced parentheses or mid-URL dots (e.g. v1.0.0...v1.0.1)
        while (candidate.Length > schemeLen)
        {
            char last = candidate[^1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'')
            {
                candidate = candidate[..^1];
                continue;
            }

            if (last == ')')
            {
                int opens = candidate.Count(c => c == '(');
                int closes = candidate.Count(c => c == ')');
                if (closes > opens)
                {
                    candidate = candidate[..^1];
                    continue;
                }
            }

            if (last == ']')
            {
                int opens = candidate.Count(c => c == '[');
                int closes = candidate.Count(c => c == ']');
                if (closes > opens)
                {
                    candidate = candidate[..^1];
                    continue;
                }
            }

            break;
        }

        if (candidate.Length <= schemeLen)
        {
            return false;
        }

        url = candidate;
        return true;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c);

    private static bool IsAsciiPunctuation(char c) =>
        c is '!' or '"' or '#' or '$' or '%' or '&' or '\'' or '(' or ')' or '*' or '+'
            or ',' or '-' or '.' or '/' or ':' or ';' or '<' or '=' or '>' or '?' or '@'
            or '[' or '\\' or ']' or '^' or '_' or '`' or '{' or '|' or '}' or '~';
}
