using System.CommandLine;
using System.Globalization;
using AskMyReport.Core.Generation;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AskMyReport.Cli.Commands;

internal static class AskCommand
{
    public static Command Create()
    {
        var questionArg = new Argument<string>("question")
        {
            Description = "The question to ask over the ingested document."
        };
        var strategyOption = new Option<string>("--strategy")
        {
            Description = "Chunking strategy index to query (structure | semantic | sized).",
            DefaultValueFactory = _ => "structure"
        };
        var topKOption = new Option<int>("--top-k")
        {
            Description = "Number of chunks to retrieve.",
            DefaultValueFactory = _ => 5
        };
        var retrieverOption = new Option<string>("--retriever")
        {
            Description = "Retriever type (vector | bm25 | hybrid).",
            DefaultValueFactory = _ => "vector"
        };

        var command = new Command("ask", "Retrieve top-k chunks and answer a question grounded in the document.")
        {
            questionArg,
            strategyOption,
            topKOption,
            retrieverOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string question = parseResult.GetValue(questionArg)!;
            string strategy = parseResult.GetValue(strategyOption)!.Trim().ToLowerInvariant();
            int topK = parseResult.GetValue(topKOption);
            string retrieverMode = parseResult.GetValue(retrieverOption)!.Trim().ToLowerInvariant();

            if (!CliWiring.AllStrategies.Contains(strategy, StringComparer.Ordinal))
            {
                Console.Error.WriteLine($"Invalid strategy '{strategy}'. Expected structure, semantic, or sized.");
                return 1;
            }

            var config = CliWiring.BuildConfiguration();
            string indexDir = CliWiring.ResolveIndexDirectory(config);
            string dbPath = Path.Combine(indexDir, $"{strategy}.db");
            if (!File.Exists(dbPath))
            {
                Console.Error.WriteLine($"Index database not found at '{dbPath}'. Run 'ingest --strategy {strategy}' first.");
                return 1;
            }

            await using var services = CliWiring.BuildServices(config, indexDir);
            var retriever = CliWiring.CreateRetriever(strategy, retrieverMode, indexDir, services);
            var retrieved = await retriever.RetrieveAsync(question, topK, ct);

            Console.WriteLine($"Retrieved {retrieved.Count} chunk(s) using strategy='{strategy}', retriever='{retrieverMode}':");
            foreach (var item in retrieved)
            {
                string heading = item.Chunk.Heading ?? "-";
                string preview = item.Chunk.Text.Replace("\r\n", " ").Replace("\n", " ");
                if (preview.Length > 140)
                {
                    preview = preview[..140] + "...";
                }
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  #{item.Rank} [{item.Chunk.Id}] score={item.Score:F4} heading=\"{heading}\" | {preview}"));
            }
            Console.WriteLine();

            var chatClient = services.GetRequiredService<IChatClient>();
            var answerer = new LlmAnswerer(chatClient);
            var result = await answerer.AnswerAsync(question, retrieved, ct);

            Console.WriteLine("Answer:");
            Console.WriteLine(result.Answer);
            if (result.TotalTokens is > 0)
            {
                Console.WriteLine();
                Console.WriteLine($"Tokens: input={result.InputTokens ?? 0}, output={result.OutputTokens ?? 0}, total={result.TotalTokens}");
            }

            return 0;
        });

        return command;
    }
}
