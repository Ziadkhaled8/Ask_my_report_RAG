using AskMyReport.Core.Models;

namespace AskMyReport.Core.Retrieval;

public sealed class HybridRetriever : IRetriever
{
    private readonly IRetriever _vectorRetriever;
    private readonly IRetriever _bm25Retriever;
    private readonly int _rrfK;
    private readonly int _candidateMultiplier;

    public HybridRetriever(
        IRetriever vectorRetriever,
        IRetriever bm25Retriever,
        int rrfK = RrfFusion.DefaultK,
        int candidateMultiplier = 3)
    {
        _vectorRetriever = vectorRetriever ?? throw new ArgumentNullException(nameof(vectorRetriever));
        _bm25Retriever = bm25Retriever ?? throw new ArgumentNullException(nameof(bm25Retriever));
        _rrfK = rrfK > 0 ? rrfK : RrfFusion.DefaultK;
        _candidateMultiplier = candidateMultiplier > 0 ? candidateMultiplier : 3;
    }

    public async Task<IReadOnlyList<ScoredChunk>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK must be positive.");
        }

        int fetchK = Math.Max(topK, topK * _candidateMultiplier);

        var vectorTask = _vectorRetriever.RetrieveAsync(query, fetchK, ct);
        var bm25Task = _bm25Retriever.RetrieveAsync(query, fetchK, ct);
        await Task.WhenAll(vectorTask, bm25Task).ConfigureAwait(false);

        return RrfFusion.Fuse([vectorTask.Result, bm25Task.Result], topK, _rrfK);
    }
}
