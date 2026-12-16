using System.Text;

namespace SkyVault.Core.Markdown;

public static partial class MarkdownParser
{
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
}
