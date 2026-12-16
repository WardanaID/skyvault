namespace SkyVault.Core.Markdown;

public static partial class MarkdownParser
{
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
