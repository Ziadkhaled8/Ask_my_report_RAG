using AskMyReport.Core.Models;

namespace AskMyReport.Core.Retrieval;

public interface IRetriever
{
    Task<IReadOnlyList<ScoredChunk>> RetrieveAsync(string query, int topK, CancellationToken ct = default);
}
