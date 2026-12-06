using System.Runtime.CompilerServices;
using AskMyReport.Core.Ai;
using AskMyReport.Core.Chunking;
using AskMyReport.Core.Eval;
using AskMyReport.Core.Generation;
using AskMyReport.Core.Models;
using AskMyReport.Core.Retrieval;
using AskMyReport.Core.Store;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Tests;

public class PipelineIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public PipelineIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AskMyReportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient SQLite file lock cleanup on Windows
        }
    }

    [Fact]
    public async Task SemanticChunker_SplitsAtTopicShift()
    {
        string doc = string.Join(" ", [
            "Alpha medical trial XDR-471 showed positive genetic biomarker sensitivity.",
            "Quantitative PCR assays confirmed marker expression levels across the medical cohort.",
            "Targeted therapeutic interventions are progressing in clinical validation.",
            "Cybersecurity operations contained malware targeting workstation WS-FIN-112.",
            "Firewall rule FN7832 blocked lateral movement to the finance server.",
            "Incident forensics linked the phishing attempt to ShadowNet Syndicate."
        ]);

        var embedder = new TopicFakeEmbeddingGenerator();
        var chunker = new SemanticChunker(embedder, percentile: 75, minChunkChars: 120, maxChunkChars: 450);
        var chunks = await chunker.ChunkAsync(doc);

        Assert.Equal(2, chunks.Count);
        Assert.Contains("XDR-471", chunks[0].Text);
        Assert.DoesNotContain("ShadowNet", chunks[0].Text);
        Assert.Contains("ShadowNet", chunks[1].Text);
    }

    [Fact]
    public async Task CachingEmbeddingGenerator_PersistsToSqliteAndAvoidsDuplicateCalls()
    {
        string cacheDb = Path.Combine(_tempDir, "cache.db");
        var inner = new TopicFakeEmbeddingGenerator();

        using (var cached = new CachingEmbeddingGenerator(inner, "test-model", cacheDb))
        {
            await cached.GenerateAsync(["hello world", "hello world", "second text"]);
            Assert.Equal(2, inner.GeneratedInputCount);
        }

        // New instance backed by same SQLite file should hit disk cache
        var inner2 = new TopicFakeEmbeddingGenerator();
        using var cached2 = new CachingEmbeddingGenerator(inner2, "test-model", cacheDb);
        var result = await cached2.GenerateAsync(["hello world", "second text"]);
        Assert.Equal(2, result.Count);
        Assert.Equal(0, inner2.GeneratedInputCount);
    }

    [Fact]
    public async Task SqliteVectorStore_SupportsVectorBm25AndHybridRetrieval()
    {
        string dbPath = Path.Combine(_tempDir, "test.db");
        var store = new SqliteVectorStore(dbPath, "structure");

        var chunks = new List<Chunk>
        {
            new("c1", "structure", 0, "Medical", "Medical research on XDR-471 syndrome and biomarker panel XDR-BioMk-v2."),
            new("c2", "structure", 1, "Software", "Software stability test case INC-2023-Q4-011 fixed memory allocation error."),
            new("c3", "structure", 2, "Cybersecurity", "Cybersecurity incident INC-2023-Q4-011 involved ShadowNet Syndicate and IP 198.51.100.24.")
        };

        var embedder = new TopicFakeEmbeddingGenerator();
        var embs = await embedder.GenerateAsync(chunks.Select(c => c.Text));
        await store.ResetAsync();
        await store.AddAsync(chunks, embs.Select(e => e.Vector.ToArray()).ToArray());

        var vectorRetriever = new VectorRetriever(store, embedder);
        var bm25Retriever = new Bm25Retriever(store);
        var hybridRetriever = new HybridRetriever(vectorRetriever, bm25Retriever);

        var bm25Hits = await bm25Retriever.RetrieveAsync("Which threat actor used 198.51.100.24 in INC-2023-Q4-011?", 3);
        Assert.NotEmpty(bm25Hits);
        Assert.Equal("c3", bm25Hits[0].Chunk.Id);

        var hybridHits = await hybridRetriever.RetrieveAsync("ShadowNet Syndicate malware 198.51.100.24", 3);
        Assert.NotEmpty(hybridHits);
        Assert.Equal("c3", hybridHits[0].Chunk.Id);
    }

    [Fact]
    public async Task EvalRunnerAndReportWriter_ProduceCompleteMarkdownReport()
    {
        string dbPath = Path.Combine(_tempDir, "eval.db");
        var store = new SqliteVectorStore(dbPath, "structure");
        var chunk = new Chunk("structure-0000", "structure", 0, "Section 3", "Overall group revenue grew 3.1% year-over-year.");
        var embedder = new TopicFakeEmbeddingGenerator();
        var emb = await embedder.GenerateAsync([chunk.Text]);
        await store.AddAsync([chunk], [emb[0].Vector.ToArray()]);

        var retriever = new VectorRetriever(store, embedder);
        var chatClient = new FakeChatClient();
        var runner = new EvalRunner(new LlmAnswerer(chatClient), new LlmJudge(chatClient));

        var questions = new List<TestQuestion>
        {
            new()
            {
                Id = "q01",
                Category = "fact-lookup",
                Question = "What was the revenue growth?",
                GoldAnswer = "3.1% year-over-year",
                EvidenceContains = "3.1% year-over-year",
                ExpectedSection = "Section 3"
            },
            new()
            {
                Id = "q02",
                Category = "unanswerable",
                Question = "What was the Q4 marketing budget?",
                GoldAnswer = "Not found in the document.",
                EvidenceContains = "",
                ExpectedSection = ""
            }
        };

        var arms = new List<EvalArm> { new("structure", "structure", retriever) };
        var stats = new List<ChunkStats> { ChunkStats.Compute("structure", [chunk]) };

        var report = await runner.RunAsync(questions, arms, stats, topK: 3, runJudge: true);
        string md = ReportWriter.FormatMarkdown(report);

        Assert.Contains("## 1. Chunk Stats", md);
        Assert.Contains("## 2. Retrieval", md);
        Assert.Contains("## 3. Answer Quality", md);
        Assert.Contains("**Hit@1**", md);
        Assert.Contains("1/1 (100%)", md);
        Assert.Contains("2/2 (100%)", md);
    }

    [Fact]
    public async Task VoyageEmbeddingGenerator_SendsCorrectPayload_SortsByIndex_AndRetriesOn429()
    {
        int calls = 0;
        string? capturedBody = null;
        string? capturedUri = null;
        string? capturedAuth = null;

        var handler = new StubHttpMessageHandler(async req =>
        {
            calls++;
            capturedUri = req.RequestUri?.ToString();
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync();

            if (calls == 1)
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"detail":"rate limit"}""")
                };
            }

            string responseJson = """
                {
                  "object": "list",
                  "data": [
                    { "object": "embedding", "index": 1, "embedding": [0.3, 0.4] },
                    { "object": "embedding", "index": 0, "embedding": [0.1, 0.2] }
                  ],
                  "model": "voyage-4",
                  "usage": { "total_tokens": 12 }
                }
                """;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, System.Text.Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var voyage = new VoyageEmbeddingGenerator(
            "https://api.voyageai.com/v1/embeddings",
            "pa-test-key",
            "voyage-4",
            httpClient);
        using var retrying = new RetryingBatchEmbeddingGenerator(voyage, batchSize: 16, maxRetries: 2);

        var options = new EmbeddingGenerationOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["input_type"] = "query" }
        };

        var result = await retrying.GenerateAsync(["first", "second"], options);

        Assert.Equal(2, calls);
        Assert.Equal("https://api.voyageai.com/v1/embeddings", capturedUri);
        Assert.Equal("Bearer pa-test-key", capturedAuth);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"input_type\":\"query\"", capturedBody);
        Assert.Equal(2, result.Count);
        Assert.Equal(new float[] { 0.1f, 0.2f }, result[0].Vector.ToArray());
        Assert.Equal(new float[] { 0.3f, 0.4f }, result[1].Vector.ToArray());
        Assert.Equal(12, result.Usage?.TotalTokenCount);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => responder(request);
    }

    private sealed class TopicFakeEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public int GeneratedInputCount { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = values.ToList();
            GeneratedInputCount += list.Count;
            var embeddings = new GeneratedEmbeddings<Embedding<float>>(list.Count);

            foreach (string text in list)
            {
                float med = ContainsAny(text, "medical", "xdr", "pcr", "clinical", "biomarker") ? 1f : 0f;
                float cyber = ContainsAny(text, "cybersecurity", "malware", "firewall", "shadownet", "198.51.100.24") ? 1f : 0f;
                float fin = ContainsAny(text, "revenue", "3.1%", "financial") ? 1f : 0f;
                float general = (med + cyber + fin) == 0f ? 1f : 0.1f;

                embeddings.Add(new Embedding<float>(new[] { med, cyber, fin, general }));
            }

            return Task.FromResult(embeddings);
        }

        private static bool ContainsAny(string text, params string[] terms) =>
            terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FakeChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            string system = list.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
            string user = list.LastOrDefault()?.Text ?? string.Empty;

            string replyText;
            if (system.Contains("impartial evaluator", StringComparison.OrdinalIgnoreCase))
            {
                replyText = """{"verdict": "correct", "rationale": "Matches gold answer."}""";
            }
            else if (user.Contains("budget", StringComparison.OrdinalIgnoreCase))
            {
                replyText = "not found in the document";
            }
            else
            {
                replyText = "Revenue grew 3.1% year-over-year [structure-0000].";
            }

            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, replyText))
            {
                Usage = new UsageDetails
                {
                    InputTokenCount = 100,
                    OutputTokenCount = 20,
                    TotalTokenCount = 120
                }
            };
            return Task.FromResult(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
