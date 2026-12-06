using AskMyReport.Core.Models;
using AskMyReport.Core.Store;

namespace AskMyReport.Core.Retrieval;

public sealed class Bm25Retriever : IRetriever
{
    private readonly SqliteVectorStore _store;

    public Bm25Retriever(SqliteVectorStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<IReadOnlyList<ScoredChunk>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        return _store.SearchBm25Async(query, topK, ct);
    }
}
