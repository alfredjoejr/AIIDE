using System.Text;
using System.Text.RegularExpressions;

namespace AIIDE.Models;

public abstract record MarkdownBlock;

public sealed record MarkdownHeadingBlock(int Level, IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownCodeBlock(string Language, string Code) : MarkdownBlock;

public sealed record MarkdownThematicBreakBlock : MarkdownBlock;

public sealed record MarkdownQuoteBlock(IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public sealed record MarkdownListItem(string Marker, int IndentLevel, IReadOnlyList<MarkdownInline> Inlines);

public sealed record MarkdownListBlock(IReadOnlyList<MarkdownListItem> Items) : MarkdownBlock;

public sealed record MarkdownTableBlock(
    IReadOnlyList<IReadOnlyList<MarkdownInline>> Headers,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownInline>>> Rows) : MarkdownBlock;

public sealed record MarkdownParagraphBlock(IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;

public abstract record MarkdownInline;

public sealed record MarkdownTextInline(string Text, bool Bold = false, bool Italic = false) : MarkdownInline;

public sealed record MarkdownCodeInline(string Code) : MarkdownInline;

public sealed record MarkdownLinkInline(string Label, string Url) : MarkdownInline;

public static partial class MarkdownParser
{
    public static IReadOnlyList<MarkdownBlock> Parse(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return [];
        }

        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var blocks = new List<MarkdownBlock>();

        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index];
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                index++;
                continue;
            }

            if (TryParseFenceStart(trimmed, out var fenceChar, out var fenceLength, out var language))
            {
                index++;
                var codeLines = new List<string>();
                while (index < lines.Length)
                {
                    var candidate = lines[index].Trim();
                    if (IsFenceEnd(candidate, fenceChar, fenceLength))
                    {
                        index++;
                        break;
                    }
                    codeLines.Add(lines[index]);
                    index++;
                }

                blocks.Add(new MarkdownCodeBlock(language, string.Join('\n', codeLines)));
                continue;
            }

            if (TryParseHeading(trimmed, out var level, out var headingText))
            {
                blocks.Add(new MarkdownHeadingBlock(level, ParseInlines(headingText)));
                index++;
                continue;
            }

            if (IsThematicBreak(trimmed))
            {
                blocks.Add(new MarkdownThematicBreakBlock());
                index++;
                continue;
            }

            if (index + 1 < lines.Length &&
                LooksLikeTableRow(trimmed) &&
                IsTableSeparatorRow(lines[index + 1].Trim()))
            {
                var headers = SplitTableRow(trimmed)
                    .Select(cell => ParseInlines(cell))
                    .ToList();
                index += 2;
                var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownInline>>>();
                while (index < lines.Length)
                {
                    var rowTrimmed = lines[index].Trim();
                    if (rowTrimmed.Length == 0 || !LooksLikeTableRow(rowTrimmed))
                    {
                        break;
                    }
                    var cells = SplitTableRow(rowTrimmed)
                        .Select(cell => ParseInlines(cell))
                        .ToList();
                    while (cells.Count < headers.Count)
                    {
                        cells.Add([]);
                    }
                    rows.Add(cells);
                    index++;
                }
                blocks.Add(new MarkdownTableBlock(headers, rows));
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (index < lines.Length)
                {
                    var currentTrimmed = lines[index].Trim();
                    if (!currentTrimmed.StartsWith('>'))
                    {
                        break;
                    }
                    var content = currentTrimmed[1..];
                    if (content.StartsWith(' '))
                    {
                        content = content[1..];
                    }
                    quoteLines.Add(content);
                    index++;
                }
                blocks.Add(new MarkdownQuoteBlock(ParseInlines(string.Join('\n', quoteLines))));
                continue;
            }

            if (TryParseListItem(line, out _, out _, out _))
            {
                var items = new List<MarkdownListItem>();
                while (index < lines.Length && TryParseListItem(lines[index], out var indent, out var marker, out var itemText))
                {
                    var itemBuilder = new StringBuilder(itemText);
                    index++;
                    while (index < lines.Length)
                    {
                        var next = lines[index];
                        var nextTrimmed = next.Trim();
                        if (nextTrimmed.Length == 0 ||
                            TryParseFenceStart(nextTrimmed, out _, out _, out _) ||
                            TryParseHeading(nextTrimmed, out _, out _) ||
                            IsThematicBreak(nextTrimmed) ||
                            nextTrimmed.StartsWith('>') ||
                            TryParseListItem(next, out _, out _, out _))
                        {
                            break;
                        }
                        if (next.StartsWith("  ", StringComparison.Ordinal) || next.StartsWith('\t'))
                        {
                            itemBuilder.Append(' ').Append(nextTrimmed);
                            index++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    items.Add(new MarkdownListItem(marker, indent, ParseInlines(itemBuilder.ToString())));
                }
                blocks.Add(new MarkdownListBlock(items));
                continue;
            }

            var paragraphLines = new List<string> { line };
            index++;
            while (index < lines.Length)
            {
                var next = lines[index];
                var nextTrimmed = next.Trim();
                if (nextTrimmed.Length == 0 ||
                    TryParseFenceStart(nextTrimmed, out _, out _, out _) ||
                    TryParseHeading(nextTrimmed, out _, out _) ||
                    IsThematicBreak(nextTrimmed) ||
                    nextTrimmed.StartsWith('>') ||
                    TryParseListItem(next, out _, out _, out _) ||
                    (index + 1 < lines.Length && LooksLikeTableRow(nextTrimmed) && IsTableSeparatorRow(lines[index + 1].Trim())))
                {
                    break;
                }
                paragraphLines.Add(next);
                index++;
            }

            blocks.Add(new MarkdownParagraphBlock(ParseInlines(string.Join('\n', paragraphLines))));
        }

        return blocks;
    }

    public static IReadOnlyList<MarkdownInline> ParseInlines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var result = new List<MarkdownInline>();
        var plain = new StringBuilder();
        var i = 0;

        void FlushPlain()
        {
            if (plain.Length > 0)
            {
                result.Add(new MarkdownTextInline(plain.ToString()));
                plain.Clear();
            }
        }

        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    result.Add(new MarkdownCodeInline(text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            if (text[i] == '[' && TryParseLink(text, i, out var label, out var url, out var nextIdx))
            {
                FlushPlain();
                result.Add(new MarkdownLinkInline(label, url));
                i = nextIdx;
                continue;
            }

            if (i + 2 < text.Length && text[i] == '*' && text[i + 1] == '*' && text[i + 2] == '*')
            {
                var close = text.IndexOf("***", i + 3, StringComparison.Ordinal);
                if (close > i + 3)
                {
                    FlushPlain();
                    result.Add(new MarkdownTextInline(text[(i + 3)..close], Bold: true, Italic: true));
                    i = close + 3;
                    continue;
                }
            }

            if (i + 1 < text.Length &&
                ((text[i] == '*' && text[i + 1] == '*') || (text[i] == '_' && text[i + 1] == '_')))
            {
                var delim = text[i] == '*' ? "**" : "__";
                var close = text.IndexOf(delim, i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain();
                    result.Add(new MarkdownTextInline(text[(i + 2)..close], Bold: true));
                    i = close + 2;
                    continue;
                }
            }

            if (text[i] == '*' &&
                i + 1 < text.Length &&
                !char.IsWhiteSpace(text[i + 1]))
            {
                var close = FindClosingItalic(text, i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    result.Add(new MarkdownTextInline(text[(i + 1)..close], Italic: true));
                    i = close + 1;
                    continue;
                }
            }

            plain.Append(text[i]);
            i++;
        }

        FlushPlain();
        return result;
    }

    private static int FindClosingItalic(string text, int start)
    {
        for (var j = start; j < text.Length; j++)
        {
            if (text[j] == '\n')
            {
                return -1;
            }
            if (text[j] == '*' &&
                (j + 1 >= text.Length || text[j + 1] != '*') &&
                !char.IsWhiteSpace(text[j - 1]))
            {
                return j;
            }
        }
        return -1;
    }

    private static bool TryParseLink(string text, int start, out string label, out string url, out int nextIndex)
    {
        label = string.Empty;
        url = string.Empty;
        nextIndex = start;

        var closeBracket = text.IndexOf(']', start + 1);
        if (closeBracket <= start + 1 || closeBracket + 1 >= text.Length || text[closeBracket + 1] != '(')
        {
            return false;
        }
        var closeParen = text.IndexOf(')', closeBracket + 2);
        if (closeParen <= closeBracket + 2)
        {
            return false;
        }

        var candidateUrl = text[(closeBracket + 2)..closeParen].Trim();
        if (!candidateUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !candidateUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        label = text[(start + 1)..closeBracket];
        url = candidateUrl;
        nextIndex = closeParen + 1;
        return true;
    }

    private static bool TryParseFenceStart(string trimmedLine, out char fenceChar, out int fenceLength, out string language)
    {
        fenceChar = '\0';
        fenceLength = 0;
        language = string.Empty;

        if (trimmedLine.Length < 3)
        {
            return false;
        }
        var first = trimmedLine[0];
        if (first is not ('`' or '~'))
        {
            return false;
        }

        var count = 0;
        while (count < trimmedLine.Length && trimmedLine[count] == first)
        {
            count++;
        }
        if (count < 3)
        {
            return false;
        }

        var info = trimmedLine[count..].Trim();
        if (first == '`' && info.Contains('`'))
        {
            return false;
        }

        fenceChar = first;
        fenceLength = count;
        language = info;
        return true;
    }

    private static bool IsFenceEnd(string trimmedLine, char fenceChar, int minLength)
    {
        if (trimmedLine.Length < minLength)
        {
            return false;
        }
        foreach (var ch in trimmedLine)
        {
            if (ch != fenceChar)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryParseHeading(string trimmedLine, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        var hashes = 0;
        while (hashes < trimmedLine.Length && hashes < 6 && trimmedLine[hashes] == '#')
        {
            hashes++;
        }
        if (hashes == 0 || hashes >= trimmedLine.Length || !char.IsWhiteSpace(trimmedLine[hashes]))
        {
            return false;
        }

        level = hashes;
        text = trimmedLine[(hashes + 1)..].Trim().TrimEnd('#').TrimEnd();
        return text.Length > 0;
    }

    private static bool IsThematicBreak(string trimmedLine)
    {
        if (trimmedLine.Length < 3)
        {
            return false;
        }
        var marker = '\0';
        var count = 0;
        foreach (var ch in trimmedLine)
        {
            if (ch == ' ')
            {
                continue;
            }
            if (ch is not ('-' or '*' or '_'))
            {
                return false;
            }
            if (marker == '\0')
            {
                marker = ch;
            }
            else if (ch != marker)
            {
                return false;
            }
            count++;
        }
        return count >= 3;
    }

    private static bool LooksLikeTableRow(string trimmedLine)
    {
        return trimmedLine.Contains('|') && (trimmedLine.StartsWith('|') || trimmedLine.EndsWith('|') || trimmedLine.Count(c => c == '|') >= 2);
    }

    private static bool IsTableSeparatorRow(string trimmedLine)
    {
        if (!LooksLikeTableRow(trimmedLine))
        {
            return false;
        }
        var cells = SplitTableRow(trimmedLine);
        return cells.Count > 0 && cells.All(cell => TableSeparatorRegex().IsMatch(cell));
    }

    private static List<string> SplitTableRow(string trimmedLine)
    {
        var span = trimmedLine.AsSpan();
        if (span.StartsWith("|"))
        {
            span = span[1..];
        }
        if (span.EndsWith("|"))
        {
            span = span[..^1];
        }
        return span.ToString().Split('|').Select(s => s.Trim()).ToList();
    }

    private static bool TryParseListItem(string line, out int indentLevel, out string marker, out string text)
    {
        indentLevel = 0;
        marker = string.Empty;
        text = string.Empty;

        var leadingSpaces = 0;
        while (leadingSpaces < line.Length && line[leadingSpaces] == ' ')
        {
            leadingSpaces++;
        }
        indentLevel = leadingSpaces / 2;
        var rest = line[leadingSpaces..];

        if (rest.Length >= 2 && rest[0] is '-' or '*' or '+' && rest[1] == ' ')
        {
            marker = "\u2022";
            text = rest[2..].TrimStart();
            return true;
        }

        var match = OrderedListRegex().Match(rest);
        if (match.Success)
        {
            marker = $"{match.Groups[1].Value}.";
            text = match.Groups[2].Value.TrimStart();
            return true;
        }

        return false;
    }

    [GeneratedRegex(@"^(\d{1,3})[.)]\s+(.*)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"^:?-{3,}:?$")]
    private static partial Regex TableSeparatorRegex();
}
