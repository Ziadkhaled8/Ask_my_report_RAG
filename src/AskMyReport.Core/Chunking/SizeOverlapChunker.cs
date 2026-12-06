using AskMyReport.Core.Models;

namespace AskMyReport.Core.Chunking;

public sealed class SizeOverlapChunker : IChunker
{
    public const int DefaultTargetChars = 800;
    public const int DefaultOverlapChars = 120;

    private readonly int _targetChars;
    private readonly int _overlapChars;

    public SizeOverlapChunker(int targetChars = DefaultTargetChars, int overlapChars = DefaultOverlapChars)
    {
        if (targetChars <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetChars), "Target size must be positive.");
        }

        if (overlapChars < 0 || overlapChars >= targetChars)
        {
            throw new ArgumentOutOfRangeException(nameof(overlapChars), "Overlap must be >= 0 and less than target size.");
        }

        _targetChars = targetChars;
        _overlapChars = overlapChars;
    }

    public string Name => "sized";

    public Task<IReadOnlyList<Chunk>> ChunkAsync(string document, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var spans = SentenceSplitter.SplitSpans(document);
        if (spans.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<Chunk>>([]);
        }

        var chunks = new List<Chunk>();
        int ordinal = 0;
        int i = 0;

        while (i < spans.Count)
        {
            ct.ThrowIfCancellationRequested();

            int startChar = spans[i].StartChar;
            int j = i;

            // Expand window up to _targetChars (snapping to sentence boundaries)
            while (j + 1 < spans.Count)
            {
                int candidateLength = spans[j + 1].EndChar - startChar;
                if (candidateLength > _targetChars)
                {
                    break;
                }
                j++;
            }

            int endChar = spans[j].EndChar;
            string chunkText = document[startChar..endChar].Trim();

            if (chunkText.Length > _targetChars && i == j)
            {
                // Single sentence exceeds targetChars -> split on word boundaries without losing characters
                foreach (var slice in SplitLongSentence(document, startChar, endChar))
                {
                    chunks.Add(new Chunk(
                        Id: $"sized-{ordinal:D4}",
                        Strategy: Name,
                        Ordinal: ordinal,
                        Heading: null,
                        Text: slice.Text,
                        StartChar: slice.StartChar,
                        EndChar: slice.EndChar));
                    ordinal++;
                }

                i = j + 1;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(chunkText))
            {
                chunks.Add(new Chunk(
                    Id: $"sized-{ordinal:D4}",
                    Strategy: Name,
                    Ordinal: ordinal,
                    Heading: null,
                    Text: chunkText,
                    StartChar: startChar,
                    EndChar: endChar));
                ordinal++;
            }

            if (j + 1 >= spans.Count)
            {
                break;
            }

            // Compute next starting sentence so trailing sentences provide ~_overlapChars of overlap
            if (_overlapChars == 0)
            {
                i = j + 1;
                continue;
            }

            int nextStart = j + 1;
            for (int k = j; k > i; k--)
            {
                int overlapLength = endChar - spans[k].StartChar;
                int withNextSentenceLength = spans[j + 1].EndChar - spans[k].StartChar;

                // Ensure the next chunk can include at least spans[j + 1] so we never emit an overlap-only chunk
                if (withNextSentenceLength > _targetChars)
                {
                    break;
                }

                if (overlapLength <= _overlapChars)
                {
                    nextStart = k;
                }
                else
                {
                    // If no sentence fit strictly under _overlapChars yet and this trailing sentence isn't huge,
                    // still include one sentence of overlap unless it would almost repeat the whole chunk.
                    if (nextStart == j + 1 && overlapLength <= _targetChars / 2)
                    {
                        nextStart = k;
                    }
                    break;
                }
            }

            i = Math.Max(i + 1, nextStart);
        }

        return Task.FromResult<IReadOnlyList<Chunk>>(chunks);
    }

    private IEnumerable<SentenceSpan> SplitLongSentence(string document, int startChar, int endChar)
    {
        int pos = startChar;
        int stepBack = _overlapChars;

        while (pos < endChar)
        {
            int maxEnd = Math.Min(endChar, pos + _targetChars);
            int splitAt = maxEnd;

            if (maxEnd < endChar)
            {
                int lastSpace = document.LastIndexOf(' ', maxEnd - 1, maxEnd - pos);
                if (lastSpace > pos + _targetChars / 3)
                {
                    splitAt = lastSpace;
                }
            }

            string text = document[pos..splitAt].Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                yield return new SentenceSpan(text, pos, splitAt);
            }

            if (splitAt >= endChar)
            {
                break;
            }

            int nextPos = Math.Max(pos + 1, splitAt - stepBack);
            if (nextPos < splitAt)
            {
                int nextSpace = document.IndexOf(' ', nextPos, splitAt - nextPos);
                if (nextSpace > pos)
                {
                    nextPos = nextSpace + 1;
                }
            }

            while (nextPos < endChar && char.IsWhiteSpace(document[nextPos]))
            {
                nextPos++;
            }

            pos = Math.Max(pos + 1, nextPos);
        }
    }
}
