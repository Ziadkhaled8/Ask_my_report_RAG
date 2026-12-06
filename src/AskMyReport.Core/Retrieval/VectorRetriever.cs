using AskMyReport.Core.Models;
using AskMyReport.Core.Store;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Retrieval;

public sealed class VectorRetriever : IRetriever
{
    private readonly IVectorStore _store;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;

    public VectorRetriever(
        IVectorStore store,
        IEmbeddingGenerator<string, Embedding<float>> embedder)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
    }

    public async Task<IReadOnlyList<ScoredChunk>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var options = new EmbeddingGenerationOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["input_type"] = "query"
            }
        };

        var embeddings = await _embedder.GenerateAsync([query], options, ct).ConfigureAwait(false);
        float[] queryVector = embeddings[0].Vector.ToArray();
        return await _store.SearchAsync(queryVector, topK, ct).ConfigureAwait(false);
    }
}
