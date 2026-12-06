using AskMyReport.Core.Models;

namespace AskMyReport.Core.Retrieval;

public static class RrfFusion
{
    public const int DefaultK = 60;

    /// <summary>
    /// Merges multiple ranked result lists using Reciprocal Rank Fusion:
    /// score(d) = Sum_i 1 / (k + rank_i(d)), where rank_i(d) is 1-based.
    /// </summary>
    public static IReadOnlyList<ScoredChunk> Fuse(
        IEnumerable<IReadOnlyList<ScoredChunk>> rankedLists,
        int topK,
        int k = DefaultK)
    {
        ArgumentNullException.ThrowIfNull(rankedLists);
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK must be positive.");
        }
        if (k <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(k), "k must be positive.");
        }

        var scores = new Dictionary<string, (Chunk Chunk, double Score, int BestRank)>(StringComparer.Ordinal);

        foreach (var list in rankedLists)
        {
            if (list is null || list.Count == 0)
            {
                continue;
            }

            // Deduplicate within a single ranked list by taking the best (lowest) rank for each chunk id.
            var seenInList = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                if (!seenInList.Add(item.Chunk.Id))
                {
                    continue;
                }

                int rank = item.Rank > 0 ? item.Rank : i + 1;
                double contribution = 1.0 / (k + rank);

                if (scores.TryGetValue(item.Chunk.Id, out var existing))
                {
                    scores[item.Chunk.Id] = (
                        existing.Chunk,
                        existing.Score + contribution,
                        Math.Min(existing.BestRank, rank));
                }
                else
                {
                    scores[item.Chunk.Id] = (item.Chunk, contribution, rank);
                }
            }
        }

        return scores.Values
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.BestRank)
            .ThenBy(x => x.Chunk.Ordinal)
            .ThenBy(x => x.Chunk.Id, StringComparer.Ordinal)
            .Take(topK)
            .Select((x, idx) => new ScoredChunk(x.Chunk, x.Score, idx + 1))
            .ToList();
    }
}
