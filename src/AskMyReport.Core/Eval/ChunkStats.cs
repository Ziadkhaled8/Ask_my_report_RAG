using AskMyReport.Core.Models;

namespace AskMyReport.Core.Eval;

public sealed record ChunkStats(
    string Strategy,
    int Count,
    int MinChars,
    double AvgChars,
    int MaxChars,
    long TotalChars)
{
    public static ChunkStats Compute(string strategy, IReadOnlyList<Chunk> chunks)
    {
        if (chunks.Count == 0)
        {
            return new ChunkStats(strategy, 0, 0, 0, 0, 0);
        }

        int min = int.MaxValue;
        int max = 0;
        long total = 0;

        foreach (var c in chunks)
        {
            int len = c.Text.Length;
            if (len < min) min = len;
            if (len > max) max = len;
            total += len;
        }

        return new ChunkStats(
            Strategy: strategy,
            Count: chunks.Count,
            MinChars: min,
            AvgChars: (double)total / chunks.Count,
            MaxChars: max,
            TotalChars: total);
    }
}
