using System.CommandLine;
using System.Globalization;
using AskMyReport.Core.Chunking;
using AskMyReport.Core.Eval;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AskMyReport.Cli.Commands;

internal static class IngestCommand
{
    public static Command Create()
    {
        var strategyOption = new Option<string>("--strategy")
        {
            Description = "Chunking strategy to ingest (structure | semantic | sized | all).",
            DefaultValueFactory = _ => "all"
        };
        var fileOption = new Option<string>("--file")
        {
            Description = "Path to the Markdown document to ingest.",
            DefaultValueFactory = _ => Path.Combine("data", "report.md")
        };
        var sizeOption = new Option<int>("--size")
        {
            Description = "Target chunk size in characters for 'sized' strategy.",
            DefaultValueFactory = _ => SizeOverlapChunker.DefaultTargetChars
        };
        var overlapOption = new Option<int>("--overlap")
        {
            Description = "Overlap size in characters for 'sized' strategy.",
            DefaultValueFactory = _ => SizeOverlapChunker.DefaultOverlapChars
        };
        var percentileOption = new Option<double>("--percentile")
        {
            Description = "Cosine distance percentile threshold (0-100] for 'semantic' strategy.",
            DefaultValueFactory = _ => SemanticChunker.DefaultPercentile
        };

        var command = new Command("ingest", "Chunk a Markdown document, embed chunks, and store them in SQLite.")
        {
            strategyOption,
            fileOption,
            sizeOption,
            overlapOption,
            percentileOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string strategyArg = parseResult.GetValue(strategyOption)!;
            string filePath = parseResult.GetValue(fileOption)!;
            int size = parseResult.GetValue(sizeOption);
            int overlap = parseResult.GetValue(overlapOption);
            double percentile = parseResult.GetValue(percentileOption);

            if (!File.Exists(filePath))
            {
                Console.Error.WriteLine($"Document not found: {filePath}");
                return 1;
            }

            var config = CliWiring.BuildConfiguration();
            string indexDir = CliWiring.ResolveIndexDirectory(config);
            await using var services = CliWiring.BuildServices(config, indexDir);

            var embedder = services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            string document = await File.ReadAllTextAsync(filePath, ct);
            var strategies = CliWiring.ExpandStrategies(strategyArg);

            foreach (string strategy in strategies)
            {
                Console.WriteLine($"[{strategy}] Chunking '{filePath}'...");
                var chunker = CliWiring.CreateChunker(strategy, services, size, overlap, percentile);
                var chunks = await chunker.ChunkAsync(document, ct);
                var stats = ChunkStats.Compute(strategy, chunks);

                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{strategy}] Generated {stats.Count} chunks (min={stats.MinChars}, avg={stats.AvgChars:F1}, max={stats.MaxChars} chars). Embedding..."));

                var embedOptions = new EmbeddingGenerationOptions
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["input_type"] = "document"
                    }
                };
                var generated = await embedder.GenerateAsync(chunks.Select(c => c.Text), embedOptions, ct);
                float[][] vectors = generated.Select(e => e.Vector.ToArray()).ToArray();

                var store = CliWiring.CreateStore(indexDir, strategy);
                await store.ResetAsync(ct);
                await store.AddAsync(chunks, vectors, ct);

                Console.WriteLine($"[{strategy}] Stored {chunks.Count} chunks in '{store.DbPath}'.");
            }

            return 0;
        });

        return command;
    }
}
