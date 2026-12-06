using System.Text.RegularExpressions;

namespace AskMyReport.Core.Chunking;

public readonly record struct SentenceSpan(string Text, int StartChar, int EndChar);

public static partial class SentenceSplitter
{
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "e.g.", "i.e.", "etc.", "vs.", "dr.", "mr.", "mrs.", "ms.", "prof.",
        "inc.", "ltd.", "corp.", "co.", "st.", "ave.", "fig.", "sec.", "no.",
        "vol.", "ref.", "doc.", "rev.", "approx.", "est.", "jan.", "feb.",
        "mar.", "apr.", "jun.", "jul.", "aug.", "sep.", "sept.", "oct.",
        "nov.", "dec."
    };

    public static IReadOnlyList<SentenceSpan> SplitSpans(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var spans = new List<SentenceSpan>();
        int len = text.Length;
        int start = SkipWhitespace(text, 0, len);
        bool inInlineCode = false;
        bool inFencedCode = false;

        int i = start;
        while (i < len)
        {
            // Check fenced code block toggle at line start
            if ((i == 0 || text[i - 1] == '\n') && IsFenceStart(text, i))
            {
                inFencedCode = !inFencedCode;
                i = SkipToLineEnd(text, i);
                continue;
            }

            char c = text[i];

            if (!inFencedCode && c == '`')
            {
                inInlineCode = !inInlineCode;
                i++;
                continue;
            }

            // Paragraph break (two newlines with optional \r or spaces/tabs) outside fenced code
            if (!inFencedCode && c == '\n')
            {
                int blankEnd = TryMatchBlankLineBreak(text, i);
                if (blankEnd > i)
                {
                    AddSpanIfNonEmpty(spans, text, start, i);
                    start = SkipWhitespace(text, blankEnd, len);
                    i = start;
                    inInlineCode = false;
                    continue;
                }

                // Single newline right after a Markdown heading line (# ...) or list item line (- / * / 1.)
                if (IsLineMarkdownHeading(text, start, i) || IsLineMarkdownListItem(text, start, i))
                {
                    AddSpanIfNonEmpty(spans, text, start, i);
                    start = SkipWhitespace(text, i + 1, len);
                    i = start;
                    inInlineCode = false;
                    continue;
                }
            }

            // Sentence-ending punctuation outside code spans
            if (!inFencedCode && !inInlineCode && (c == '.' || c == '!' || c == '?'))
            {
                if (IsSentenceTerminator(text, i))
                {
                    int end = i + 1;
                    // Include closing quotes/brackets immediately after punctuation
                    while (end < len && (text[end] == '"' || text[end] == '\'' || text[end] == ')' || text[end] == ']'))
                    {
                        end++;
                    }

                    // Must be followed by whitespace or end-of-text
                    if (end == len || char.IsWhiteSpace(text[end]))
                    {
                        AddSpanIfNonEmpty(spans, text, start, end);
                        start = SkipWhitespace(text, end, len);
                        i = start;
                        continue;
                    }
                }
            }

            i++;
        }

        if (start < len)
        {
            AddSpanIfNonEmpty(spans, text, start, len);
        }

        return spans;
    }

    public static IReadOnlyList<string> Split(string text) =>
        SplitSpans(text).Select(s => s.Text).ToList();

    private static bool IsSentenceTerminator(string text, int index)
    {
        char c = text[index];
        if (c == '!' || c == '?')
        {
            return true;
        }

        // Ellipsis "..."
        if (index + 1 < text.Length && text[index + 1] == '.')
        {
            return false;
        }
        if (index > 0 && text[index - 1] == '.')
        {
            // Could be end of e.g., i.e., J.P.
            // Check abbreviation
        }

        // Decimal number or IP address: digit before and digit after (e.g. 3.1, 198.51.100.24)
        if (index > 0 && char.IsDigit(text[index - 1]) &&
            index + 1 < text.Length && char.IsDigit(text[index + 1]))
        {
            return false;
        }

        // List marker like "1. " or "10. " at start of line
        if (IsOrderedListMarker(text, index))
        {
            return false;
        }

        // Extract token ending at index (inclusive)
        int tokenStart = index;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]) && text[tokenStart - 1] != '(' && text[tokenStart - 1] != '[')
        {
            tokenStart--;
        }

        string token = text[tokenStart..(index + 1)];

        // Known abbreviations
        if (Abbreviations.Contains(token))
        {
            return false;
        }

        // Initials like "J.P." or "K.L." or single uppercase letter "A."
        if (SingleOrMultiInitialRegex().IsMatch(token))
        {
            return false;
        }

        return true;
    }

    private static bool IsOrderedListMarker(string text, int dotIndex)
    {
        int p = dotIndex - 1;
        if (p < 0 || !char.IsDigit(text[p]))
        {
            return false;
        }

        while (p >= 0 && char.IsDigit(text[p]))
        {
            p--;
        }

        while (p >= 0 && (text[p] == ' ' || text[p] == '\t'))
        {
            p--;
        }

        return p < 0 || text[p] == '\n';
    }

    private static bool IsLineMarkdownHeading(string text, int lineStart, int lineEnd)
    {
        int p = lineStart;
        while (p < lineEnd && (text[p] == ' ' || text[p] == '\t'))
        {
            p++;
        }

        return p < lineEnd && text[p] == '#';
    }

    private static bool IsLineMarkdownListItem(string text, int lineStart, int lineEnd)
    {
        int p = lineStart;
        while (p < lineEnd && (text[p] == ' ' || text[p] == '\t'))
        {
            p++;
        }

        if (p + 1 < lineEnd && (text[p] == '-' || text[p] == '*' || text[p] == '+') && text[p + 1] == ' ')
        {
            return true;
        }

        int d = p;
        while (d < lineEnd && char.IsDigit(text[d]))
        {
            d++;
        }

        return d > p && d + 1 < lineEnd && text[d] == '.' && text[d + 1] == ' ';
    }

    private static int TryMatchBlankLineBreak(string text, int newlineIndex)
    {
        int p = newlineIndex + 1;
        while (p < text.Length && (text[p] == ' ' || text[p] == '\t' || text[p] == '\r'))
        {
            p++;
        }

        if (p < text.Length && text[p] == '\n')
        {
            while (p < text.Length && (text[p] == '\n' || text[p] == '\r' || text[p] == ' ' || text[p] == '\t'))
            {
                p++;
            }
            return p;
        }

        return newlineIndex;
    }

    private static bool IsFenceStart(string text, int lineStart)
    {
        int p = lineStart;
        while (p < text.Length && text[p] == ' ')
        {
            p++;
        }

        if (p + 2 >= text.Length)
        {
            return false;
        }

        return (text[p] == '`' && text[p + 1] == '`' && text[p + 2] == '`')
            || (text[p] == '~' && text[p + 1] == '~' && text[p + 2] == '~');
    }

    private static int SkipToLineEnd(string text, int index)
    {
        while (index < text.Length && text[index] != '\n')
        {
            index++;
        }
        return index < text.Length ? index + 1 : index;
    }

    private static int SkipWhitespace(string text, int index, int len)
    {
        while (index < len && char.IsWhiteSpace(text[index]))
        {
            index++;
        }
        return index;
    }

    private static void AddSpanIfNonEmpty(List<SentenceSpan> spans, string text, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(text[start]))
        {
            start++;
        }
        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        if (end > start)
        {
            spans.Add(new SentenceSpan(text[start..end], start, end));
        }
    }

    [GeneratedRegex(@"^([A-Za-z]\.){1,4}$")]
    private static partial Regex SingleOrMultiInitialRegex();
}
