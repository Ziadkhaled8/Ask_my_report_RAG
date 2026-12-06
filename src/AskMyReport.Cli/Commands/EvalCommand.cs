using System.CommandLine;
using System.Text.Json;
using AskMyReport.Core.Eval;
using AskMyReport.Core.Generation;
using AskMyReport.Core.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AskMyReport.Cli.Commands;

internal static class EvalCommand
{
    public static Command Create()
    {
        var questionsOption = new Option<string>("--questions")
        {
            Description = "Path to the test questions JSON file.",
            DefaultValueFactory = _ => Path.Combine("data", "questions.json")
        };
        var outOption = new Option<string>("--out")
        {
            Description = "Output Markdown report path.",
            DefaultValueFactory = _ => Path.Combine("docs", "results.md")
        };
        var topKOption = new Option<int>("--top-k")
        {
            Description = "Number of chunks to retrieve per question.",
            DefaultValueFactory = _ => 5
        };
        var retrieverOption = new Option<string>("--retriever")
        {
            Description = "Primary retriever mode across strategies (vector | bm25 | hybrid).",
            DefaultValueFactory = _ => "vector"
        };
        var includeHybridOption = new Option<bool>("--include-hybrid")
        {
            Description = "Include a fourth hybrid (BM25 + Vector RRF) comparison column when --retriever is vector.",
            DefaultValueFactory = _ => true
        };
        var hybridStrategyOption = new Option<string>("--hybrid-strategy")
        {
            Description = "Chunking strategy used for the fourth hybrid comparison column.",
            DefaultValueFactory = _ => "sized"
        };
        var noJudgeOption = new Option<bool>("--no-judge")
        {
            Description = "Skip LLM-as-judge answer grading and only run retrieval + answer generation.",
            DefaultValueFactory = _ => false
        };

        var command = new Command("eval", "Run the evaluation question set across strategies and generate a Markdown report.")
        {
            questionsOption,
            outOption,
            topKOption,
            retrieverOption,
            includeHybridOption,
            hybridStrategyOption,
            noJudgeOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string questionsPath = parseResult.GetValue(questionsOption)!;
            string outPath = parseResult.GetValue(outOption)!;
            int topK = parseResult.GetValue(topKOption);
            string retrieverMode = parseResult.GetValue(retrieverOption)!.Trim().ToLowerInvariant();
            bool includeHybrid = parseResult.GetValue(includeHybridOption);
            string hybridStrategy = parseResult.GetValue(hybridStrategyOption)!.Trim().ToLowerInvariant();
            bool noJudge = parseResult.GetValue(noJudgeOption);

            if (!File.Exists(questionsPath))
            {
                Console.Error.WriteLine($"Questions file not found: {questionsPath}");
                return 1;
            }

            string json = await File.ReadAllTextAsync(questionsPath, ct);
            var questions = JsonSerializer.Deserialize<List<TestQuestion>>(json) ?? [];
            if (questions.Count == 0)
            {
                Console.Error.WriteLine($"No questions found in '{questionsPath}'.");
                return 1;
            }

            var config = CliWiring.BuildConfiguration();
            string indexDir = CliWiring.ResolveIndexDirectory(config);
            await using var services = CliWiring.BuildServices(config, indexDir);

            var chunkStats = new List<ChunkStats>();
            var arms = new List<EvalArm>();

            foreach (string strategy in CliWiring.AllStrategies)
            {
                var store = CliWiring.CreateStore(indexDir, strategy);
                if (!File.Exists(store.DbPath))
                {
                    Console.Error.WriteLine($"Missing index for strategy '{strategy}' at '{store.DbPath}'. Run 'ingest --strategy all' first.");
                    return 1;
                }

                var chunks = await store.GetChunksAsync(ct);
                chunkStats.Add(ChunkStats.Compute(strategy, chunks));

                string label = retrieverMode == "vector" ? strategy : $"{strategy} ({retrieverMode})";
                arms.Add(new EvalArm(label, strategy, CliWiring.CreateRetriever(strategy, retrieverMode, indexDir, services)));
            }

            if (retrieverMode == "vector" && includeHybrid)
            {
                if (!CliWiring.AllStrategies.Contains(hybridStrategy, StringComparer.Ordinal))
                {
                    Console.Error.WriteLine($"Invalid --hybrid-strategy '{hybridStrategy}'. Expected structure, semantic, or sized.");
                    return 1;
                }

                arms.Add(new EvalArm(
                    $"hybrid ({hybridStrategy})",
                    hybridStrategy,
                    CliWiring.CreateRetriever(hybridStrategy, "hybrid", indexDir, services)));
            }

            var chatClient = services.GetRequiredService<IChatClient>();
            var answerer = new LlmAnswerer(chatClient);
            var judge = noJudge ? null : new LlmJudge(chatClient);
            var runner = new EvalRunner(answerer, judge);

            var report = await runner.RunAsync(
                questions: questions,
                arms: arms,
                chunkStats: chunkStats,
                topK: topK,
                runJudge: !noJudge,
                onProgress: msg => Console.WriteLine(msg),
                ct: ct);

            await ReportWriter.WriteAsync(outPath, report, ct);
            Console.WriteLine($"Evaluation complete. Report written to '{outPath}'.");
            return 0;
        });

        return command;
    }
}
