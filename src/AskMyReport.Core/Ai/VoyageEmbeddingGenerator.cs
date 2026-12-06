using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Ai;

/// <summary>
/// <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> implementation for Voyage AI's /v1/embeddings REST API.
/// </summary>
public sealed class VoyageEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Uri _embeddingsUri;
    private readonly string _apiKey;
    private readonly string _model;

    public VoyageEmbeddingGenerator(
        string endpoint,
        string apiKey,
        string model,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("Voyage endpoint cannot be empty.", nameof(endpoint));
        }
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("Voyage API key cannot be empty.", nameof(apiKey));
        }
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Voyage model cannot be empty.", nameof(model));
        }

        _embeddingsUri = NormalizeEmbeddingsUri(endpoint);
        _apiKey = apiKey;
        _model = model;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient();
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        if (inputs.Count == 0)
        {
            return new GeneratedEmbeddings<Embedding<float>>([]);
        }

        string effectiveModel = options?.ModelId ?? _model;
        string? inputType = null;
        if (options?.AdditionalProperties is not null &&
            options.AdditionalProperties.TryGetValue("input_type", out object? rawInputType) &&
            rawInputType is string s &&
            !string.IsNullOrWhiteSpace(s))
        {
            inputType = s;
        }

        var payload = new VoyageEmbeddingRequest(
            Model: effectiveModel,
            Input: inputs,
            InputType: inputType,
            OutputDimension: options?.Dimensions);

        using var request = new HttpRequestMessage(HttpMethod.Post, _embeddingsUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Content = JsonContent.Create(payload, options: JsonOptions);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException(
                $"Voyage AI embeddings request failed ({(int)response.StatusCode} {response.ReasonPhrase}): {errorBody}",
                inner: null,
                statusCode: response.StatusCode);
        }

        var parsed = await response.Content.ReadFromJsonAsync<VoyageEmbeddingResponse>(JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        if (parsed?.Data is null || parsed.Data.Count != inputs.Count)
        {
            throw new InvalidOperationException(
                $"Voyage AI returned {parsed?.Data?.Count ?? 0} embeddings for {inputs.Count} inputs.");
        }

        var ordered = parsed.Data.OrderBy(d => d.Index).ToList();
        var result = new GeneratedEmbeddings<Embedding<float>>(ordered.Count);
        foreach (var item in ordered)
        {
            result.Add(new Embedding<float>(item.Embedding) { ModelId = parsed.Model ?? effectiveModel });
        }

        if (parsed.Usage?.TotalTokens is long totalTokens)
        {
            result.Usage = new UsageDetails { TotalTokenCount = totalTokens };
        }

        return result;
    }

    internal static Uri NormalizeEmbeddingsUri(string endpoint)
    {
        string trimmed = endpoint.Trim().TrimEnd('/');
        if (!trimmed.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
        {
            trimmed += "/embeddings";
        }

        return new Uri(trimmed, UriKind.Absolute);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private sealed record VoyageEmbeddingRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] IReadOnlyList<string> Input,
        [property: JsonPropertyName("input_type")] string? InputType,
        [property: JsonPropertyName("output_dimension")] int? OutputDimension);

    private sealed record VoyageEmbeddingResponse(
        [property: JsonPropertyName("data")] List<VoyageEmbeddingItem> Data,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("usage")] VoyageUsage? Usage);

    private sealed record VoyageEmbeddingItem(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("embedding")] float[] Embedding);

    private sealed record VoyageUsage(
        [property: JsonPropertyName("total_tokens")] long? TotalTokens);
}
