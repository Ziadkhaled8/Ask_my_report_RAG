using AskMyReport.Core.Models;

namespace AskMyReport.Core.Chunking;

public sealed class StructureChunker : IChunker
{
    public const int DefaultMaxChunkChars = 6000;

    private readonly int _maxChunkChars;

    public StructureChunker(int maxChunkChars = DefaultMaxChunkChars)
    {
        if (maxChunkChars <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkChars), "Max chunk size must be positive.");
        }

        _maxChunkChars = maxChunkChars;
    }

    public string Name => "structure";

    public Task<IReadOnlyList<Chunk>> ChunkAsync(string document, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(document))
        {
            return Task.FromResult<IReadOnlyList<Chunk>>([]);
        }

        var lines = ScanLines(document);
        var h2Sections = SplitByHeadingLevel(document, lines, levelPrefix: "## ");

        var chunks = new List<Chunk>();
        int ordinal = 0;

        foreach (var section in h2Sections)
        {
            ct.ThrowIfCancellationRequested();
            string rawText = document[section.StartChar..section.EndChar].Trim();
            if (string.IsNullOrWhiteSpace(rawText))
            {
                continue;
            }

            if (rawText.Length <= _maxChunkChars)
            {
                string textWithHeading = EnsureHeadingPrefix(rawText, section.Heading, subHeading: null);
                chunks.Add(new Chunk(
                    Id: $"structure-{ordinal:D4}",
                    Strategy: Name,
                    Ordinal: ordinal,
                    Heading: section.Heading,
                    Text: textWithHeading,
                    StartChar: section.StartChar,
                    EndChar: section.EndChar));
                ordinal++;
                continue;
            }

            // Guard: section exceeds max size -> sub-split on ### headers, then paragraphs
            var sectionLines = ScanLines(document, section.StartChar, section.EndChar);
            var subSections = SplitByHeadingLevel(document, sectionLines, levelPrefix: "### ", section.StartChar, section.EndChar);

            foreach (var sub in subSections)
            {
                string subRaw = document[sub.StartChar..sub.EndChar].Trim();
                if (string.IsNullOrWhiteSpace(subRaw))
                {
                    continue;
                }

                string? combinedHeading = CombineHeadings(section.Heading, sub.Heading);

                if (subRaw.Length <= _maxChunkChars)
                {
                    string textWithHeading = EnsureHeadingPrefix(subRaw, section.Heading, sub.Heading);
                    chunks.Add(new Chunk(
                        Id: $"structure-{ordinal:D4}",
                        Strategy: Name,
                        Ordinal: ordinal,
                        Heading: combinedHeading,
                        Text: textWithHeading,
                        StartChar: sub.StartChar,
                        EndChar: sub.EndChar));
                    ordinal++;
                }
                else
                {
                    foreach (var paraChunk in SplitByParagraphs(document, sub.StartChar, sub.EndChar, section.Heading, sub.Heading))
                    {
                        chunks.Add(paraChunk with
                        {
                            Id = $"structure-{ordinal:D4}",
                            Ordinal = ordinal
                        });
                        ordinal++;
                    }
                }
            }
        }

        return Task.FromResult<IReadOnlyList<Chunk>>(chunks);
    }

    private IEnumerable<Chunk> SplitByParagraphs(
        string document,
        int rangeStart,
        int rangeEnd,
        string? sectionHeading,
        string? subHeading)
    {
        string prefix = BuildHeadingPrefix(sectionHeading, subHeading);
        int effectiveMax = Math.Max(200, _maxChunkChars - prefix.Length);

        var paragraphs = GetParagraphSpans(document, rangeStart, rangeEnd);
        if (paragraphs.Count == 0)
        {
            yield break;
        }

        string? combinedHeading = CombineHeadings(sectionHeading, subHeading);
        var currentParts = new List<string>();
        int currentStart = paragraphs[0].StartChar;
        int currentEnd = paragraphs[0].StartChar;
        int currentLength = 0;

        foreach (var para in paragraphs)
        {
            string paraText = document[para.StartChar..para.EndChar].Trim();
            if (string.IsNullOrWhiteSpace(paraText))
            {
                continue;
            }

            // If a single paragraph is larger than effectiveMax, flush current and sentence-split it
            if (paraText.Length > effectiveMax)
            {
                if (currentParts.Count > 0)
                {
                    string flushed = ApplyPrefix(string.Join("\n\n", currentParts), prefix);
                    yield return new Chunk(string.Empty, Name, 0, combinedHeading, flushed, currentStart, currentEnd);
                    currentParts.Clear();
                    currentLength = 0;
                }

                foreach (var oversized in SplitOversizedParagraph(document, para.StartChar, para.EndChar, effectiveMax, prefix, combinedHeading))
                {
                    yield return oversized;
                }

                currentStart = para.EndChar;
                currentEnd = para.EndChar;
                continue;
            }

            int addedLength = currentParts.Count == 0 ? paraText.Length : paraText.Length + 2;
            if (currentParts.Count > 0 && currentLength + addedLength > effectiveMax)
            {
                string flushed = ApplyPrefix(string.Join("\n\n", currentParts), prefix);
                yield return new Chunk(string.Empty, Name, 0, combinedHeading, flushed, currentStart, currentEnd);
                currentParts.Clear();
                currentLength = 0;
                currentStart = para.StartChar;
            }

            if (currentParts.Count == 0)
            {
                currentStart = para.StartChar;
            }

            currentParts.Add(paraText);
            currentLength += currentParts.Count == 1 ? paraText.Length : paraText.Length + 2;
            currentEnd = para.EndChar;
        }

        if (currentParts.Count > 0)
        {
            string flushed = ApplyPrefix(string.Join("\n\n", currentParts), prefix);
            yield return new Chunk(string.Empty, Name, 0, combinedHeading, flushed, currentStart, currentEnd);
        }
    }

    private IEnumerable<Chunk> SplitOversizedParagraph(
        string document,
        int start,
        int end,
        int effectiveMax,
        string prefix,
        string? heading)
    {
        string slice = document[start..end];
        var sentences = SentenceSplitter.SplitSpans(slice);
        if (sentences.Count <= 1)
        {
            for (int offset = 0; offset < slice.Length; offset += effectiveMax)
            {
                int take = Math.Min(effectiveMax, slice.Length - offset);
                string part = slice.Substring(offset, take).Trim();
                if (!string.IsNullOrWhiteSpace(part))
                {
                    yield return new Chunk(string.Empty, Name, 0, heading, ApplyPrefix(part, prefix), start + offset, start + offset + take);
                }
            }
            yield break;
        }

        var batch = new List<SentenceSpan>();
        int batchLen = 0;
        foreach (var s in sentences)
        {
            int nextLen = batch.Count == 0 ? s.Text.Length : batchLen + 1 + s.Text.Length;
            if (batch.Count > 0 && nextLen > effectiveMax)
            {
                string text = slice[batch[0].StartChar..batch[^1].EndChar].Trim();
                yield return new Chunk(string.Empty, Name, 0, heading, ApplyPrefix(text, prefix), start + batch[0].StartChar, start + batch[^1].EndChar);
                batch.Clear();
                batchLen = 0;
            }

            batch.Add(s);
            batchLen = batch.Count == 1 ? s.Text.Length : batchLen + 1 + s.Text.Length;
        }

        if (batch.Count > 0)
        {
            string text = slice[batch[0].StartChar..batch[^1].EndChar].Trim();
            yield return new Chunk(string.Empty, Name, 0, heading, ApplyPrefix(text, prefix), start + batch[0].StartChar, start + batch[^1].EndChar);
        }
    }

    private static List<SectionRange> SplitByHeadingLevel(
        string document,
        List<LineInfo> lines,
        string levelPrefix,
        int rangeStart = 0,
        int? rangeEnd = null)
    {
        int docEnd = rangeEnd ?? document.Length;
        var sections = new List<SectionRange>();
        bool inCodeFence = false;
        char fenceChar = '\0';

        int currentStart = rangeStart;
        string? currentHeading = null;
        bool seenFirstHeading = false;

        foreach (var line in lines)
        {
            string trimmedStart = line.Text.TrimStart();
            if (IsFenceLine(trimmedStart, out char currentFence))
            {
                if (!inCodeFence)
                {
                    inCodeFence = true;
                    fenceChar = currentFence;
                }
                else if (currentFence == fenceChar)
                {
                    inCodeFence = false;
                    fenceChar = '\0';
                }
                continue;
            }

            if (!inCodeFence && trimmedStart.StartsWith(levelPrefix, StringComparison.Ordinal))
            {
                string headingText = trimmedStart[levelPrefix.Length..].Trim();

                if (line.StartChar > currentStart)
                {
                    string prior = document[currentStart..line.StartChar].Trim();
                    if (!string.IsNullOrWhiteSpace(prior))
                    {
                        string? headingToUse = seenFirstHeading
                            ? currentHeading
                            : ExtractH1Heading(prior) ?? (levelPrefix == "## " ? "Preamble" : null);
                        sections.Add(new SectionRange(headingToUse, currentStart, line.StartChar));
                    }
                }

                currentStart = line.StartChar;
                currentHeading = headingText;
                seenFirstHeading = true;
            }
        }

        if (docEnd > currentStart)
        {
            string tail = document[currentStart..docEnd].Trim();
            if (!string.IsNullOrWhiteSpace(tail))
            {
                string? headingToUse = seenFirstHeading
                    ? currentHeading
                    : ExtractH1Heading(tail) ?? (levelPrefix == "## " ? "Preamble" : null);
                sections.Add(new SectionRange(headingToUse, currentStart, docEnd));
            }
        }

        return sections;
    }

    private static string? ExtractH1Heading(string text)
    {
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                return trimmed[2..].Trim();
            }
        }

        return null;
    }

    private static string EnsureHeadingPrefix(string rawText, string? sectionHeading, string? subHeading)
    {
        if (subHeading is null)
        {
            if (string.IsNullOrWhiteSpace(sectionHeading) || rawText.StartsWith("## ", StringComparison.Ordinal))
            {
                return rawText;
            }

            return rawText.StartsWith("# ", StringComparison.Ordinal)
                ? rawText
                : $"## {sectionHeading}\n\n{rawText}";
        }

        string prefix = BuildHeadingPrefix(sectionHeading, subHeading);
        return ApplyPrefix(rawText, prefix);
    }

    private static string BuildHeadingPrefix(string? sectionHeading, string? subHeading)
    {
        if (!string.IsNullOrWhiteSpace(sectionHeading) && !string.IsNullOrWhiteSpace(subHeading))
        {
            return $"## {sectionHeading}\n### {subHeading}\n\n";
        }
        if (!string.IsNullOrWhiteSpace(sectionHeading))
        {
            return $"## {sectionHeading}\n\n";
        }
        if (!string.IsNullOrWhiteSpace(subHeading))
        {
            return $"### {subHeading}\n\n";
        }
        return string.Empty;
    }

    private static string ApplyPrefix(string body, string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return body;
        }

        if (body.StartsWith(prefix.TrimEnd(), StringComparison.Ordinal))
        {
            return body;
        }

        // Avoid duplicating ### subheading if body already begins with it
        string[] prefixLines = prefix.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (prefixLines.Length == 2 && body.StartsWith(prefixLines[1], StringComparison.Ordinal))
        {
            return $"{prefixLines[0]}\n\n{body}";
        }

        return prefix + body;
    }

    private static string? CombineHeadings(string? sectionHeading, string? subHeading)
    {
        if (!string.IsNullOrWhiteSpace(sectionHeading) && !string.IsNullOrWhiteSpace(subHeading))
        {
            return $"{sectionHeading} > {subHeading}";
        }

        return subHeading ?? sectionHeading;
    }

    private static List<(int StartChar, int EndChar)> GetParagraphSpans(string document, int rangeStart, int rangeEnd)
    {
        var spans = new List<(int StartChar, int EndChar)>();
        var lines = ScanLines(document, rangeStart, rangeEnd);

        bool inFence = false;
        char fenceChar = '\0';
        int paraStart = -1;
        int paraEnd = -1;

        foreach (var line in lines)
        {
            string trimmed = line.Text.TrimStart();
            if (IsFenceLine(trimmed, out char fc))
            {
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = fc;
                }
                else if (fc == fenceChar)
                {
                    inFence = false;
                    fenceChar = '\0';
                }
            }

            if (!inFence && string.IsNullOrWhiteSpace(line.Text))
            {
                if (paraStart >= 0)
                {
                    spans.Add((paraStart, paraEnd));
                    paraStart = -1;
                }
                continue;
            }

            if (paraStart < 0)
            {
                paraStart = line.StartChar;
            }
            paraEnd = line.EndChar;
        }

        if (paraStart >= 0)
        {
            spans.Add((paraStart, paraEnd));
        }

        return spans;
    }

    private static List<LineInfo> ScanLines(string document, int rangeStart = 0, int? rangeEnd = null)
    {
        int end = rangeEnd ?? document.Length;
        var lines = new List<LineInfo>();
        int pos = rangeStart;

        while (pos < end)
        {
            int newline = document.IndexOf('\n', pos, end - pos);
            if (newline < 0)
            {
                lines.Add(new LineInfo(pos, end, document[pos..end]));
                break;
            }

            int lineContentEnd = newline > pos && document[newline - 1] == '\r' ? newline - 1 : newline;
            lines.Add(new LineInfo(pos, lineContentEnd, document[pos..lineContentEnd]));
            pos = newline + 1;
        }

        return lines;
    }

    private static bool IsFenceLine(string trimmedStart, out char fenceChar)
    {
        if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
        {
            fenceChar = '`';
            return true;
        }

        if (trimmedStart.StartsWith("~~~", StringComparison.Ordinal))
        {
            fenceChar = '~';
            return true;
        }

        fenceChar = '\0';
        return false;
    }

    private readonly record struct LineInfo(int StartChar, int EndChar, string Text);
    private readonly record struct SectionRange(string? Heading, int StartChar, int EndChar);
}
