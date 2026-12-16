using System.Text;

namespace SkyVault.Core.Markdown;

public static partial class MarkdownParser
{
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
}
