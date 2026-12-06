using System.Numerics.Tensors;
using AskMyReport.Core.Models;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Chunking;

public sealed class SemanticChunker : IChunker
{
    public const double DefaultPercentile = 90.0;
    public const int DefaultMinChunkChars = 300;
    public const int DefaultMaxChunkChars = 1500;
    public const int DefaultWindowRadius = 1; // radius 1 => 3-sentence sliding window

    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    private readonly double _percentile;
    private readonly int _minChunkChars;
    private readonly int _maxChunkChars;
    private readonly int _windowRadius;

    public SemanticChunker(
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        double percentile = DefaultPercentile,
        int minChunkChars = DefaultMinChunkChars,
        int maxChunkChars = DefaultMaxChunkChars,
        int windowRadius = DefaultWindowRadius)
    {
        _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        if (percentile is <= 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be in (0, 100].");
        }
        if (minChunkChars < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minChunkChars), "Min chunk chars must be >= 0.");
        }
        if (maxChunkChars <= 0 || maxChunkChars < minChunkChars)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkChars), "Max chunk chars must be > 0 and >= minChunkChars.");
        }
        if (windowRadius < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowRadius), "Window radius must be >= 0.");
        }

        _percentile = percentile;
        _minChunkChars = minChunkChars;
        _maxChunkChars = maxChunkChars;
        _windowRadius = windowRadius;
    }

    public string Name => "semantic";

    public async Task<IReadOnlyList<Chunk>> ChunkAsync(string document, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var spans = SentenceSplitter.SplitSpans(document);
        if (spans.Count == 0)
        {
            return [];
        }

        if (spans.Count == 1)
        {
            string onlyText = document[spans[0].StartChar..spans[0].EndChar].Trim();
            return string.IsNullOrWhiteSpace(onlyText)
                ? []
                : [new Chunk("semantic-0000", Name, 0, null, onlyText, spans[0].StartChar, spans[0].EndChar)];
        }

        // Build sliding windows around each sentence for embedding stability
        var windows = new string[spans.Count];
        for (int i = 0; i < spans.Count; i++)
        {
            int from = Math.Max(0, i - _windowRadius);
            int to = Math.Min(spans.Count - 1, i + _windowRadius);
            windows[i] = string.Join(" ", Enumerable.Range(from, to - from + 1).Select(idx => spans[idx].Text));
        }

        var embeddings = await _embedder.GenerateAsync(windows, cancellationToken: ct).ConfigureAwait(false);
        if (embeddings.Count != spans.Count)
        {
            throw new InvalidOperationException(
                $"Expected {spans.Count} embeddings for semantic chunking, but got {embeddings.Count}.");
        }

        // Cosine distance between consecutive window embeddings: distances[i] is boundary after sentence i
        var distances = new double[spans.Count - 1];
        for (int i = 0; i < spans.Count - 1; i++)
        {
            distances[i] = CosineDistance(embeddings[i].Vector.Span, embeddings[i + 1].Vector.Span);
        }

        double threshold = ComputePercentile(distances, _percentile);

        // Segment sentences into chunks respecting min/max size constraints
        var ranges = new List<(int FirstSpan, int LastSpan)>();
        int startIdx = 0;

        while (startIdx < spans.Count)
        {
            int endIdx = startIdx;
            int bestSplitInRange = -1;
            double bestSplitDistance = -1;

            while (endIdx < spans.Count - 1)
            {
                int currentLen = spans[endIdx].EndChar - spans[startIdx].StartChar;
                int nextLen = spans[endIdx + 1].EndChar - spans[startIdx].StartChar;

                if (nextLen > _maxChunkChars && currentLen >= _minChunkChars)
                {
                    // Prefer the strongest semantic break seen after minChunkChars if available
                    if (bestSplitInRange >= startIdx)
                    {
                        endIdx = bestSplitInRange;
                    }
                    break;
                }

                if (currentLen >= _minChunkChars)
                {
                    double d = distances[endIdx];
                    if (d >= bestSplitDistance)
                    {
                        bestSplitDistance = d;
                        bestSplitInRange = endIdx;
                    }

                    if (d > threshold)
                    {
                        break;
                    }
                }

                endIdx++;
            }

            ranges.Add((startIdx, endIdx));
            startIdx = endIdx + 1;
        }

        // Merge tiny trailing chunk if it falls below minChunkChars and merging stays bounded
        if (ranges.Count >= 2)
        {
            var last = ranges[^1];
            var prev = ranges[^2];
            int lastLen = spans[last.LastSpan].EndChar - spans[last.FirstSpan].StartChar;
            int mergedLen = spans[last.LastSpan].EndChar - spans[prev.FirstSpan].StartChar;
            if (lastLen < _minChunkChars && mergedLen <= (int)(_maxChunkChars * 1.35))
            {
                ranges[^2] = (prev.FirstSpan, last.LastSpan);
                ranges.RemoveAt(ranges.Count - 1);
            }
        }

        var chunks = new List<Chunk>(ranges.Count);
        for (int ordinal = 0; ordinal < ranges.Count; ordinal++)
        {
            var (first, last) = ranges[ordinal];
            int startChar = spans[first].StartChar;
            int endChar = spans[last].EndChar;
            string text = document[startChar..endChar].Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                chunks.Add(new Chunk(
                    Id: $"semantic-{chunks.Count:D4}",
                    Strategy: Name,
                    Ordinal: chunks.Count,
                    Heading: null,
                    Text: text,
                    StartChar: startChar,
                    EndChar: endChar));
            }
        }

        return chunks;
    }

    internal static double CosineDistance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
        {
            return 1.0;
        }

        float normA = TensorPrimitives.Norm(a);
        float normB = TensorPrimitives.Norm(b);
        if (normA == 0f || normB == 0f)
        {
            return 1.0;
        }

        float sim = TensorPrimitives.Dot(a, b) / (normA * normB);
        sim = Math.Clamp(sim, -1f, 1f);
        return 1.0 - sim;
    }

    internal static double ComputePercentile(double[] values, double percentile)
    {
        if (values.Length == 0)
        {
            return 0.0;
        }

        var sorted = (double[])values.Clone();
        Array.Sort(sorted);

        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        double rank = (percentile / 100.0) * (sorted.Length - 1);
        int lower = (int)Math.Floor(rank);
        int upper = (int)Math.Ceiling(rank);
        if (lower == upper)
        {
            return sorted[lower];
        }

        double weight = rank - lower;
        return sorted[lower] + weight * (sorted[upper] - sorted[lower]);
    }
}
