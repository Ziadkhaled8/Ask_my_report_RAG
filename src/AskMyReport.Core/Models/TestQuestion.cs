using System.Text.Json.Serialization;

namespace AskMyReport.Core.Models;

public sealed record TestQuestion
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("category")]
    public required string Category { get; init; }

    [JsonPropertyName("question")]
    public required string Question { get; init; }

    [JsonPropertyName("goldAnswer")]
    public required string GoldAnswer { get; init; }

    [JsonPropertyName("evidenceContains")]
    public string? EvidenceContains { get; init; }

    [JsonPropertyName("expectedSection")]
    public string? ExpectedSection { get; init; }
}
