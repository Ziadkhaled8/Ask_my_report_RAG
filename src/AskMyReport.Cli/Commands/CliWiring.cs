using AskMyReport.Core.Ai;
using AskMyReport.Core.Chunking;
using AskMyReport.Core.Retrieval;
using AskMyReport.Core.Store;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AskMyReport.Cli.Commands;

internal static class CliWiring
{
    public static readonly string[] AllStrategies = ["structure", "semantic", "sized"];

    public static IConfiguration BuildConfiguration()
    {
        return new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"), optional: true, reloadOnChange: false)
            .AddUserSecrets<Program>(optional: true)
            .AddEnvironmentVariables()
            .Build();
    }

    public static ServiceProvider BuildServices(IConfiguration configuration, string indexDirectory)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        string cacheDbPath = Path.Combine(indexDirectory, "embedding_cache.db");
        services.AddAskMyReportAi(configuration, cacheDbPath);
        return services.BuildServiceProvider();
    }

    public static string ResolveIndexDirectory(IConfiguration configuration, string? overrideDir = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return overrideDir;
        }

        return configuration["Storage:IndexDirectory"] ?? Path.Combine("data", "index");
    }

    public static IReadOnlyList<string> ExpandStrategies(string strategy)
    {
        string normalized = strategy.Trim().ToLowerInvariant();
        if (normalized == "all")
        {
            return AllStrategies;
        }

        if (AllStrategies.Contains(normalized, StringComparer.Ordinal))
        {
            return [normalized];
        }

        throw new ArgumentException($"Unknown strategy '{strategy}'. Expected structure, semantic, sized, or all.");
    }

    public static SqliteVectorStore CreateStore(string indexDirectory, string strategy)
    {
        string dbPath = Path.Combine(indexDirectory, $"{strategy}.db");
        return new SqliteVectorStore(dbPath, strategy);
    }

    public static IChunker CreateChunker(
        string strategy,
        IServiceProvider services,
        int sizeChars,
        int overlapChars,
        double semanticPercentile)
    {
        return strategy switch
        {
            "structure" => new StructureChunker(),
            "sized" => new SizeOverlapChunker(sizeChars, overlapChars),
            "semantic" => new SemanticChunker(
                services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                percentile: semanticPercentile),
            _ => throw new ArgumentException($"Unknown strategy '{strategy}'.")
        };
    }

    public static IRetriever CreateRetriever(
        string strategy,
        string retrieverMode,
        string indexDirectory,
        IServiceProvider services)
    {
        var store = CreateStore(indexDirectory, strategy);
        string mode = retrieverMode.Trim().ToLowerInvariant();

        return mode switch
        {
            "vector" => new VectorRetriever(
                store,
                services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()),
            "bm25" => new Bm25Retriever(store),
            "hybrid" => new HybridRetriever(
                new VectorRetriever(store, services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()),
                new Bm25Retriever(store)),
            _ => throw new ArgumentException($"Unknown retriever '{retrieverMode}'. Expected vector, bm25, or hybrid.")
        };
    }
}
