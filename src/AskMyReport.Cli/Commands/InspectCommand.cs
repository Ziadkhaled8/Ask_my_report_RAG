using System.CommandLine;
using System.Globalization;
using AskMyReport.Core.Chunking;
using AskMyReport.Core.Eval;
using AskMyReport.Core.Models;
using Microsoft.Extensions.Configuration;

namespace AskMyReport.Cli.Commands;

internal static class InspectCommand
{
    public static Command Create()
    {
        var strategyOption = new Option<string>("--strategy")
        {
            Description = "Chunking strategy to inspect (structure | semantic | sized | all).",
            DefaultValueFactory = _ => "all"
        };
        var fileOption = new Option<string>("--file")
        {
            Description = "Path to the Markdown document.",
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
        var previewCountOption = new Option<int>("--preview")
        {
            Description = "Number of sample chunks to print per strategy.",
            DefaultValueFactory = _ => 3
        };
        var fromStoreOption = new Option<bool>("--from-store")
        {
            Description = "Read existing chunks from SQLite index instead of re-chunking the file.",
            DefaultValueFactory = _ => false
        };

        var command = new Command("inspect", "Print chunk stats and sample chunks for a strategy.")
        {
            strategyOption,
            fileOption,
            sizeOption,
            overlapOption,
            percentileOption,
            previewCountOption,
            fromStoreOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string strategyArg = parseResult.GetValue(strategyOption)!;
            string filePath = parseResult.GetValue(fileOption)!;
            int size = parseResult.GetValue(sizeOption);
            int overlap = parseResult.GetValue(overlapOption);
            double percentile = parseResult.GetValue(percentileOption);
            int previewCount = parseResult.GetValue(previewCountOption);
            bool fromStore = parseResult.GetValue(fromStoreOption);

            var config = CliWiring.BuildConfiguration();
            string indexDir = CliWiring.ResolveIndexDirectory(config);
            await using var services = CliWiring.BuildServices(config, indexDir);

            IReadOnlyList<string> strategies = CliWiring.ExpandStrategies(strategyArg);
            string? document = null;

            if (!fromStore)
            {
                if (!File.Exists(filePath))
                {
                    Console.Error.WriteLine($"Document not found: {filePath}");
                    return 1;
                }
                document = await File.ReadAllTextAsync(filePath, ct);
            }

            foreach (string strategy in strategies)
            {
                IReadOnlyList<Chunk> chunks;
                if (fromStore)
                {
                    var store = CliWiring.CreateStore(indexDir, strategy);
                    if (!File.Exists(store.DbPath))
                    {
                        Console.WriteLine($"[{strategy}] No index found at {store.DbPath}. Run 'ingest' first.");
                        continue;
                    }
                    chunks = await store.GetChunksAsync(ct);
                }
                else
                {
                    try
                    {
                        var chunker = CliWiring.CreateChunker(strategy, services, size, overlap, percentile);
                        chunks = await chunker.ChunkAsync(document!, ct);
                    }
                    catch (InvalidOperationException ex) when (strategy == "semantic" && strategies.Count > 1)
                    {
                        // If inspecting 'all' before configuring embeddings, fall back to existing store if present or skip cleanly
                        var store = CliWiring.CreateStore(indexDir, strategy);
                        if (File.Exists(store.DbPath))
                        {
                            chunks = await store.GetChunksAsync(ct);
                            Console.WriteLine($"[{strategy}] (Loaded from existing store because embeddings are not configured: {ex.Message})");
                        }
                        else
                        {
                            Console.WriteLine($"[{strategy}] Skipped: {ex.Message}");
                            Console.WriteLine();
                            continue;
                        }
                    }
                }

                var stats = ChunkStats.Compute(strategy, chunks);
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"=== Strategy: {stats.Strategy} | count={stats.Count} | min={stats.MinChars} | avg={stats.AvgChars:F1} | max={stats.MaxChars} ==="));

                foreach (var chunk in chunks.Take(Math.Max(0, previewCount)))
                {
                    string heading = chunk.Heading ?? "-";
                    string preview = chunk.Text.Replace("\r\n", " ").Replace("\n", " ");
                    if (preview.Length > 200)
                    {
                        preview = preview[..200] + "...";
                    }
                    Console.WriteLine($"  [{chunk.Id}] ({chunk.Text.Length} chars, heading={heading}): {preview}");
                }
                Console.WriteLine();
            }

            return 0;
        });

        return command;
    }
}
