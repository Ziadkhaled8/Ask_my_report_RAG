using System.ClientModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenAI;

namespace AskMyReport.Core.Ai;

public static class AiServiceCollectionExtensions
{
    public static IServiceCollection AddAskMyReportAi(
        this IServiceCollection services,
        IConfiguration configuration,
        string? embeddingCacheDbPath = null)
    {
        services.Configure<AiOptions>(configuration.GetSection(AiOptions.SectionName));

        services.AddSingleton<IChatClient>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<AiOptions>>().Value.Chat;
            ValidateEndpointConfigured(opts, "Ai:Chat");

            var client = CreateOpenAiClient(opts)
                .GetChatClient(opts.Model)
                .AsIChatClient();

            return client;
        });

        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<AiOptions>>().Value.Embeddings;
            ValidateEndpointConfigured(opts, "Ai:Embeddings");

            IEmbeddingGenerator<string, Embedding<float>> raw = IsVoyageProvider(opts)
                ? new VoyageEmbeddingGenerator(opts.Endpoint, opts.ApiKey, opts.Model)
                : CreateOpenAiClient(opts)
                    .GetEmbeddingClient(opts.Model)
                    .AsIEmbeddingGenerator();

            var batched = new RetryingBatchEmbeddingGenerator(raw, opts.BatchSize, opts.MaxRetries);
            return new CachingEmbeddingGenerator(batched, opts.Model, embeddingCacheDbPath);
        });

        return services;
    }

    private static bool IsVoyageProvider(AiEndpointOptions opts)
    {
        if (opts.Provider.Equals("Voyage", StringComparison.OrdinalIgnoreCase) ||
            opts.Provider.Equals("VoyageAI", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (opts.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return opts.Endpoint.Contains("voyageai.com", StringComparison.OrdinalIgnoreCase);
    }

    private static OpenAIClient CreateOpenAiClient(AiEndpointOptions opts)
    {
        string apiKey = string.IsNullOrWhiteSpace(opts.ApiKey) ? "no-key" : opts.ApiKey;
        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(opts.Endpoint)
        };
        return new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
    }

    private static void ValidateEndpointConfigured(AiEndpointOptions opts, string sectionPath)
    {
        if (string.IsNullOrWhiteSpace(opts.Endpoint))
        {
            throw new InvalidOperationException($"{sectionPath}:Endpoint must be configured.");
        }

        if (string.IsNullOrWhiteSpace(opts.Model) ||
            opts.Model.StartsWith("your-", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{sectionPath}:Model is not configured. Set it in appsettings.json, user-secrets, or env var ({sectionPath.Replace(":", "__", StringComparison.Ordinal)}__Model).");
        }

        if (string.IsNullOrWhiteSpace(opts.ApiKey) && !IsLocalEndpoint(opts.Endpoint))
        {
            throw new InvalidOperationException(
                $"{sectionPath}:ApiKey is empty for non-local endpoint '{opts.Endpoint}'. Set it via user-secrets or env var ({sectionPath.Replace(":", "__", StringComparison.Ordinal)}__ApiKey).");
        }
    }

    private static bool IsLocalEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback
            || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("127.0.0.1", StringComparison.Ordinal);
    }
}
