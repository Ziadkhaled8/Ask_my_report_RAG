namespace AskMyReport.Core.Models;

public sealed record Chunk(
    string Id,
    string Strategy,
    int Ordinal,
    string? Heading,
    string Text,
    int StartChar = 0,
    int EndChar = 0);
