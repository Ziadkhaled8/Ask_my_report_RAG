using AskMyReport.Core.Models;

namespace AskMyReport.Core.Store;

public interface IVectorStore
{
    Task ResetAsync(CancellationToken ct = default);
    Task AddAsync(IReadOnlyList<Chunk> chunks, float[][] embeddings, CancellationToken ct = default);
    Task<IReadOnlyList<ScoredChunk>> SearchAsync(float[] queryEmbedding, int topK, CancellationToken ct = default);
}
