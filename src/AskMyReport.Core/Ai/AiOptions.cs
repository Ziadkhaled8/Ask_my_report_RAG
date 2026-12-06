namespace AskMyReport.Core.Ai;

public sealed class AiOptions
{
    public const string SectionName = "Ai";

    public AiEndpointOptions Chat { get; set; } = new();
    public AiEndpointOptions Embeddings { get; set; } = new();
}

public sealed class AiEndpointOptions
{
    public string Provider { get; set; } = "Auto";
    public string Endpoint { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int BatchSize { get; set; } = 32;
    public int MaxRetries { get; set; } = 4;
}
