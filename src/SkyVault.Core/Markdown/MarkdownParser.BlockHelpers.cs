using System.Text;

namespace SkyVault.Core.Markdown;

public static partial class MarkdownParser
{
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
}
