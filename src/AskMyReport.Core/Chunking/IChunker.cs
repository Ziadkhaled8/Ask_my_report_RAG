using AskMyReport.Core.Models;

namespace AskMyReport.Core.Chunking;

public interface IChunker
{
    string Name { get; }
    Task<IReadOnlyList<Chunk>> ChunkAsync(string document, CancellationToken ct = default);
}
