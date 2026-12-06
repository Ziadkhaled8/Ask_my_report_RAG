# Ask My Report — Implementation Plan

A .NET 10 CLI that answers questions over one long document using RAG, and compares three chunking strategies side by side.

## 1. Goals

- Ingest one long Markdown document three different ways (structure, semantic, size + overlap).
- Embed every chunk, store it with its original text, and retrieve top-k for a question.
- Have an LLM (through a provider-neutral AI abstraction) answer from the retrieved chunks only.
- Run 8-10 test questions (including traps) against all three strategies and produce a comparison report.
- Stretch: add BM25 keyword search and merge with vector search via Reciprocal Rank Fusion (RRF).

## 2. Key Decisions

| Concern | Choice | Why |
|---|---|---|
| Runtime | .NET 10, C# 14 | Target stack |
| CLI framework | `System.CommandLine` | Official, subcommands + options |
| AI abstraction | `Microsoft.Extensions.AI` (`IChatClient`, `IEmbeddingGenerator`) | Provider-neutral; no vendor SDK types leak into the code |
| AI provider | Any OpenAI-compatible endpoint via `Microsoft.Extensions.AI.OpenAI` (OpenAI, Azure OpenAI, Ollama, OpenRouter, LM Studio, ...) | Switching provider is a config change; local Ollama makes runs free |
| Embeddings | `IEmbeddingGenerator<string, Embedding<float>>` | Same abstraction, separate model (and optionally separate endpoint) from chat |
| Vector store | SQLite (`Microsoft.Data.Sqlite`), embeddings as `BLOB`, brute-force cosine in C# | Zero infra, plenty fast for a few thousand chunks; one DB file per strategy |
| Keyword search (stretch) | SQLite FTS5 (`bm25()`) | Built into SQLite, no extra dependency |
| Config | `appsettings.json` + env vars / user-secrets (`Ai:Chat:*`, `Ai:Embeddings:*`) | Keep secrets out of the repo |
| Tests | xUnit for chunkers + RRF | Pure logic, easy to unit test |

Swap point: put the store behind `IVectorStore` so Qdrant or `sqlite-vec` can replace brute-force later without touching the rest.

### AI configuration

```json
{
  "Ai": {
    "Chat":       { "Endpoint": "https://api.openai.com/v1", "ApiKey": "", "Model": "your-chat-model" },
    "Embeddings": { "Endpoint": "https://api.openai.com/v1", "ApiKey": "", "Model": "your-embedding-model" }
  }
}
```

Keys go in user-secrets or env vars (`Ai__Chat__ApiKey`). For a local run, point both endpoints at Ollama (`http://localhost:11434/v1`). Chat and embeddings are configured separately because some providers offer only one of the two.

```csharp
// AiServiceCollectionExtensions.cs (check current package API names)
IChatClient chat = new OpenAIClient(new ApiKeyCredential(o.Chat.ApiKey),
        new OpenAIClientOptions { Endpoint = new Uri(o.Chat.Endpoint) })
    .GetChatClient(o.Chat.Model).AsIChatClient();

IEmbeddingGenerator<string, Embedding<float>> embedder =
    new OpenAIClient(new ApiKeyCredential(o.Embeddings.ApiKey),
        new OpenAIClientOptions { Endpoint = new Uri(o.Embeddings.Endpoint) })
    .GetEmbeddingClient(o.Embeddings.Model).AsIEmbeddingGenerator();
```

All other code depends only on `IChatClient` and `IEmbeddingGenerator`, so no provider types appear outside this one file.

## 3. Document Choice

Pick a document that has real `##` structure, is 50+ pages, and has a section where a trap word appears out of context.

- A public company annual report / 10-K converted to Markdown (sections like Risk Factors, Balance Sheet, Legal Proceedings).
- Or a product manual, or your own product docs.

Save it as `data/report.md`. Keep a copy of the source link in `data/README.md`.

## 4. Project Structure

```
AskMyReport/
├── AskMyReport.slnx
├── README.md
├── data/
│   ├── report.md                  # the source document
│   ├── questions.json             # 8-10 test questions + gold answers
│   └── index/                     # generated, gitignored
│       ├── structure.db
│       ├── semantic.db
│       └── sized.db
├── src/
│   ├── AskMyReport.Cli/
│   │   ├── Program.cs             # root command + DI wiring
│   │   └── Commands/
│   │       ├── IngestCommand.cs   # ingest --strategy <s> --file <path>
│   │       ├── AskCommand.cs      # ask "question" --strategy <s> --top-k 5
│   │       ├── EvalCommand.cs     # eval --questions data/questions.json
│   │       └── InspectCommand.cs  # inspect --strategy <s>  (chunk stats, dump chunks)
│   └── AskMyReport.Core/
│       ├── Models/
│       │   ├── Chunk.cs           # Id, Strategy, Text, Heading, Ordinal, StartChar, EndChar
│       │   ├── ScoredChunk.cs     # Chunk + Score + Rank
│       │   └── TestQuestion.cs
│       ├── Chunking/
│       │   ├── IChunker.cs
│       │   ├── StructureChunker.cs
│       │   ├── SemanticChunker.cs
│       │   ├── SizeOverlapChunker.cs
│       │   └── SentenceSplitter.cs
│       ├── Ai/
│       │   ├── AiOptions.cs
│       │   ├── AiServiceCollectionExtensions.cs
│       │   └── CachingEmbeddingGenerator.cs   # hash(text) -> vector, avoids re-paying
│       ├── Store/
│       │   ├── IVectorStore.cs
│       │   └── SqliteVectorStore.cs
│       ├── Retrieval/
│       │   ├── IRetriever.cs
│       │   ├── VectorRetriever.cs
│       │   ├── Bm25Retriever.cs           # stretch
│       │   └── RrfFusion.cs               # stretch
│       ├── Generation/
│       │   ├── LlmAnswerer.cs          # prompt + call IChatClient
│       │   └── LlmJudge.cs             # optional: grade answer vs gold
│       └── Eval/
│           ├── EvalRunner.cs
│           └── ReportWriter.cs            # writes docs/results.md
├── tests/
│   └── AskMyReport.Core.Tests/
│       ├── StructureChunkerTests.cs
│       ├── SizeOverlapChunkerTests.cs
│       └── RrfFusionTests.cs
└── docs/
    └── results.md                 # generated comparison + your written conclusions
```

## 5. Core Contracts

```csharp
public sealed record Chunk(string Id, string Strategy, int Ordinal, string? Heading, string Text);
public sealed record ScoredChunk(Chunk Chunk, double Score, int Rank);

public interface IChunker
{
    string Name { get; }
    Task<IReadOnlyList<Chunk>> ChunkAsync(string document, CancellationToken ct = default);
}

// No custom AI interfaces: use Microsoft.Extensions.AI directly.
//   IEmbeddingGenerator<string, Embedding<float>> embedder;
//   var vectors = await embedder.GenerateAsync(texts, cancellationToken: ct);  // vectors[i].Vector
//   IChatClient chat;
//   var reply = await chat.GetResponseAsync(messages, options, ct);            // reply.Text

public interface IVectorStore
{
    Task ResetAsync(CancellationToken ct = default);
    Task AddAsync(IReadOnlyList<Chunk> chunks, float[][] embeddings, CancellationToken ct = default);
    Task<IReadOnlyList<ScoredChunk>> SearchAsync(float[] queryEmbedding, int topK, CancellationToken ct = default);
}

public interface IRetriever
{
    Task<IReadOnlyList<ScoredChunk>> RetrieveAsync(string query, int topK, CancellationToken ct = default);
}
```

SQLite schema (one DB per strategy):

```sql
CREATE TABLE chunks (
  id        TEXT PRIMARY KEY,
  ordinal   INTEGER NOT NULL,
  heading   TEXT,
  text      TEXT NOT NULL,      -- original text kept next to the embedding
  embedding BLOB NOT NULL       -- float32[] as bytes
);
-- stretch
CREATE VIRTUAL TABLE chunks_fts USING fts5(text, content='chunks', content_rowid='rowid');
```

## 6. Chunking Strategies

### 6.1 Structure-based
- Split on `## ` headers (outside code fences).
- Prepend the heading to the chunk text so the embedding knows its section.
- Guard: if a section exceeds a max size (say 2,000 tokens), sub-split on `### `, then fall back to paragraphs.
- Preamble before the first `##` becomes its own chunk.

### 6.2 Semantic
1. Split into sentences (`SentenceSplitter`).
2. Embed each sentence (or a sliding window of 3 for stability).
3. Compute cosine distance between consecutive embeddings.
4. Start a new chunk where distance is above a percentile threshold (start at the 90th percentile; make it a CLI option).
5. Enforce min and max chunk size so it never produces one-sentence or giant chunks.

Optional variant: ask the LLM to propose split points per section and compare against the embedding approach.

### 6.3 Size-based with overlap
- Target ~800 characters (or ~200 tokens), overlap ~15%.
- Snap boundaries to the nearest sentence end so words are not cut in half.
- Make `--size` and `--overlap` options so you can run a small sweep.

## 7. Build Phases

### Phase 0: Scaffold
- [ ] `dotnet new sln` + `console` (Cli) + `classlib` (Core) + `xunit` (Tests)
- [ ] Add packages: `System.CommandLine`, `Microsoft.Data.Sqlite`, `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.OpenAI`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Configuration.Json`, `Microsoft.Extensions.Configuration.EnvironmentVariables`, `Microsoft.Extensions.Configuration.UserSecrets`
- [ ] `Program.cs` with the four subcommands stubbed
- [ ] `.gitignore` includes `data/index/` and any `.env`

### Phase 1: Chunkers
- [ ] `IChunker`, `Chunk`, `SentenceSplitter`
- [ ] `StructureChunker` + tests
- [ ] `SizeOverlapChunker` + tests (check overlap, no empty chunks, boundaries)
- [ ] `inspect` command: prints chunk count, min/avg/max size, and the first 3 chunks for each strategy
- [ ] Do not move on until the stats look sane

### Phase 2: Embeddings + store
- [ ] `AiServiceCollectionExtensions`: build `IChatClient` and `IEmbeddingGenerator` from `AiOptions`; batch embedding calls and retry on 429/5xx
- [ ] `CachingEmbeddingGenerator` (decorator over `IEmbeddingGenerator`) keyed by SHA-256 of text + model
- [ ] `SqliteVectorStore` with cosine search (normalize at insert, then dot product at search)
- [ ] `SemanticChunker` (needs embeddings, so it comes after this)
- [ ] `ingest --strategy structure|semantic|sized|all`

### Phase 3: Retrieval + answer
- [ ] `VectorRetriever` (embed the query with the same generator, then top-k)
- [ ] `LlmAnswerer` (built on `IChatClient`)
  - System prompt: answer only from the provided chunks, cite chunk ids, say "not found in the document" when unsupported
  - Put chunks in the user message, e.g. `<chunk id="..." heading="...">...</chunk>`
- [ ] `ask "question" --strategy structure --top-k 5` prints retrieved chunks (id, score, heading, preview) then the answer

### Phase 4: Test set + eval 
- [ ] Write `questions.json` (see section 8)
- [ ] `EvalRunner`: for each question and each strategy, run retrieval, then answer, then record the result
- [ ] Retrieval check: does any top-k chunk contain the gold evidence string (`evidenceContains`)? Record the rank of the first hit.
- [ ] Answer check: LLM-as-judge against the gold answer (`correct | partial | wrong`), plus a manual review pass, since the judge can be wrong
- [ ] `ReportWriter` outputs `docs/results.md`

### Phase 5: Compare + write-up 
- [ ] Read the report and write conclusions by hand in `docs/results.md`
- [ ] Note which strategy won per question type and why (see section 9)

### Phase 6: Stretch, hybrid search + RRF
- [ ] `Bm25Retriever` over FTS5 (`ORDER BY bm25(chunks_fts)`)
- [ ] `RrfFusion`: `score(d) = Σ 1 / (k + rank_i(d))` with `k = 60`
- [ ] Add `--retriever vector|bm25|hybrid` to `ask` and `eval`
- [ ] Re-run eval and add a hybrid column to the report
- [ ] Unit test RRF with hand-computed rankings

## 8. Test Questions (`data/questions.json`)

```json
{
  "id": "q01",
  "category": "trap",
  "question": "How many bugs did engineers fix this year?",
  "goldAnswer": "…",
  "evidenceContains": "…",
  "expectedSection": "…"
}
```

Aim for 8-10 spread across these types:

| # | Type | What it tests |
|---|---|---|
| 1-2 | Direct fact lookup | Baseline: a number or name in one section |
| 3 | **Trap** (the "bug" style) | A keyword appears in an unrelated section (e.g. "bug" in a risk factor, "revenue" in a legal note) |
| 4 | **Second trap** | Same idea with a different word; pick one from your own document |
| 5 | Paraphrase / vocabulary gap | Question wording differs from the document's (hurts BM25, helps vectors) |
| 6 | Exact term / identifier | A rare term, code, or name (helps BM25, can hurt vectors) |
| 7 | Multi-chunk answer | Needs info from two adjacent paragraphs (stresses chunk boundaries) |
| 8 | Table or numeric detail | Tests how chunkers treat tables |
| 9 | Unanswerable | Not in the document; the right answer is "not found" |
| 10 | Section-scoped | Needs the heading for context (e.g. "What are the risks related to X?") |

Write the gold answers and evidence strings before you run anything, so you cannot unconsciously fit them to the results.

## 9. Comparison Report (what `results.md` should contain)

1. **Chunk stats table**: strategy, chunk count, min / avg / max size.
2. **Retrieval table**: rows are questions, columns are strategies, cells are `rank of first correct chunk` (or `miss`).
3. **Answer table**: same shape, cells are `correct / partial / wrong`.
4. **Summary row**: hit@1, hit@5, and answer accuracy per strategy (plus hybrid if done).
5. **Failure notes**: for every wrong answer, which chunk was retrieved instead and why.
6. **Conclusions** (hand-written): which strategy suits this document, what the trap showed, and what you would change.

Questions to answer in the write-up:
- Did structure-based chunks fall for the trap, or did the heading prefix help?
- Did semantic chunking earn its extra embedding cost?
- Did overlap fix the boundary question (#7)?
- Did hybrid search fix anything vectors missed, and did it break anything?

## 10. CLI Usage (target)

```bash
dotnet run --project src/AskMyReport.Cli -- ingest --file data/report.md --strategy all
dotnet run --project src/AskMyReport.Cli -- inspect --strategy semantic
dotnet run --project src/AskMyReport.Cli -- ask "How many bugs did engineers fix this year?" --strategy structure --top-k 5
dotnet run --project src/AskMyReport.Cli -- eval --questions data/questions.json --out docs/results.md
# stretch
dotnet run --project src/AskMyReport.Cli -- ask "..." --strategy sized --retriever hybrid
```

## 11. Risks and Gotchas

- **Embedding cost / rate limits**: semantic chunking embeds every sentence. Cache aggressively and batch requests.
- **Embedding model consistency**: index and query with the same embedding model; changing it means re-ingesting everything.
- **Judge bias**: an LLM judge can be lenient, so spot-check manually.
- **Non-determinism**: set `Temperature = 0` in `ChatOptions` for answers and the judge.
- **Fair comparison**: use the same `top-k` and the same answer prompt for every strategy. Note that chunk sizes differ, so the amount of context sent to the model differs too; record the token count per run.
- **Markdown parsing**: do not split on `## ` inside fenced code blocks.
- **Overfitting to your test set**: with ~10 questions, treat differences of one question as noise.

## 12. Definition of Done

- [ ] All three strategies ingest from one command
- [ ] `ask` shows retrieved chunks and a grounded answer
- [ ] 8-10 questions with gold answers, including at least one trap and one unanswerable
- [ ] `results.md` generated and conclusions written
- [ ] Chunker and RRF unit tests passing
- [ ] README with setup, env vars, and example output
- [ ] (Stretch) hybrid retriever with RRF and a fourth column in the report