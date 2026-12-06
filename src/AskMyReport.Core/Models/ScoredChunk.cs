namespace AskMyReport.Core.Models;

public sealed record ScoredChunk(Chunk Chunk, double Score, int Rank);
