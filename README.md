# Ask My Report

A .NET 10 CLI that answers questions over a Markdown document using Retrieval-Augmented Generation (RAG), and compares three chunking strategies (`structure`, `semantic`, `sized`) plus hybrid retrieval (`vector` + SQLite FTS5 `bm25` merged with Reciprocal Rank Fusion).

## Architecture

- **`AskMyReport.Core`**
  - **Chunking** (`IChunker`):
    - `StructureChunker`: splits on `##` headings outside fenced code blocks, prepends heading context, and sub-splits oversized sections on `###` then paragraphs.
    - `SemanticChunker`: embeds 3-sentence sliding windows, computes consecutive cosine distances, and splits above the configurable percentile threshold (default 90th) within min/max size bounds.
    - `SizeOverlapChunker`: chunks to a target character size (default 800) with ~15% overlap (default 120), snapped to sentence boundaries via `SentenceSplitter`.
  - **AI** (`Microsoft.Extensions.AI` + `Microsoft.Extensions.AI.OpenAI`):
    - `AiServiceCollectionExtensions`: registers `IChatClient` and `IEmbeddingGenerator<string, Embedding<float>>` from `Ai:Chat` and `Ai:Embeddings`.
    - `RetryingBatchEmbeddingGenerator`: batches embedding calls and retries transient HTTP 429/5xx errors.
    - `CachingEmbeddingGenerator`: caches embeddings by SHA-256 of `(model, text)` in memory and `data/index/embedding_cache.db`.
  - **Storage & Retrieval**:
    - `SqliteVectorStore` (`IVectorStore`): stores chunk text + L2-normalized `float32` embeddings as SQLite `BLOB`s and maintains an FTS5 virtual table (`chunks_fts`) for BM25 keyword search.
    - `VectorRetriever`, `Bm25Retriever`, `HybridRetriever`, and `RrfFusion` (`k = 60`).
  - **Generation & Evaluation**:
    - `LlmAnswerer` (`Temperature = 0`), `LlmJudge` (`correct | partial | wrong`), `EvalRunner`, and `ReportWriter` (`docs/results.md`).
- **`AskMyReport.Cli`**: `System.CommandLine` CLI with `inspect`, `ingest`, `ask`, and `eval` subcommands.
- **`AskMyReport.Core.Tests`**: xUnit tests for chunkers, RRF fusion, caching, SQLite vector + BM25 search, and evaluation reporting.

## Setup

### 1. Configure AI Endpoints & Keys

Default placeholders live in [src/AskMyReport.Cli/appsettings.json](src/AskMyReport.Cli/appsettings.json):

```json
{
  "Ai": {
    "Chat":       { "Endpoint": "https://api.openai.com/v1", "ApiKey": "", "Model": "your-chat-model" },
    "Embeddings": { "Endpoint": "https://api.openai.com/v1", "ApiKey": "", "Model": "your-embedding-model" }
  }
}
```

Do **not** commit real API keys. Override via **user-secrets** or **environment variables**:

#### Option A: OpenAI (or any OpenAI-compatible cloud endpoint)

```powershell
# PowerShell environment variables
$env:Ai__Chat__Model = "gpt-4o-mini"
$env:Ai__Chat__ApiKey = "sk-..."
$env:Ai__Embeddings__Model = "text-embedding-3-small"
$env:Ai__Embeddings__ApiKey = "sk-..."
```

Or with .NET User Secrets:

```powershell
dotnet user-secrets --project src/AskMyReport.Cli set "Ai:Chat:Model" "gpt-4o-mini"
dotnet user-secrets --project src/AskMyReport.Cli set "Ai:Chat:ApiKey" "sk-..."
dotnet user-secrets --project src/AskMyReport.Cli set "Ai:Embeddings:Model" "text-embedding-3-small"
dotnet user-secrets --project src/AskMyReport.Cli set "Ai:Embeddings:ApiKey" "sk-..."
```

#### Option B: Local Ollama (free, no API key needed)

```powershell
$env:Ai__Chat__Endpoint = "http://localhost:11434/v1"
$env:Ai__Chat__Model = "llama3.2"
$env:Ai__Embeddings__Endpoint = "http://localhost:11434/v1"
$env:Ai__Embeddings__Model = "nomic-embed-text"
```

#### Option C: Voyage AI Embeddings (`voyage-4` / `voyage-3.5`)

Voyage AI is auto-detected when `Ai:Embeddings:Endpoint` contains `voyageai.com` (or when `Ai:Embeddings:Provider` is set to `"Voyage"`). Both `https://api.voyageai.com/v1` and `https://api.voyageai.com/v1/embeddings` are accepted, and `input_type` (`"document"` on `ingest`, `"query"` on `ask`/`eval`) is sent automatically.

```powershell
$env:Ai__Embeddings__Endpoint = "https://api.voyageai.com/v1/embeddings"
$env:Ai__Embeddings__Model = "voyage-4"
$env:Ai__Embeddings__ApiKey = "pa-..."
```

## Usage

### Inspect chunks (works offline for `structure` and `sized`)

```powershell
dotnet run --project src/AskMyReport.Cli -- inspect --file data/report.md --strategy all
```

Example output:

```text
=== Strategy: structure | count=14 | min=452 | avg=1509.4 | max=1827 ===
  [structure-0000] (1827 chars, heading=Annual Interdisciplinary Research Review: Cross-Domain Insights): # **Annual Interdisciplinary Research Review: Cross-Domain Insights**...
...
```

### Ingest & embed all three strategies

```powershell
dotnet run --project src/AskMyReport.Cli -- ingest --file data/report.md --strategy all
```

### Ask a question

```powershell
dotnet run --project src/AskMyReport.Cli -- ask "Which threat actor group and command-and-control IP address were associated with INC-2023-Q4-011?" --strategy structure --top-k 5
dotnet run --project src/AskMyReport.Cli -- ask "Which threat actor group and command-and-control IP address were associated with INC-2023-Q4-011?" --strategy sized --retriever hybrid --top-k 5
```

### Run full evaluation and generate `docs/results.md`

```powershell
dotnet run --project src/AskMyReport.Cli -- eval --questions data/questions.json --out docs/results.md --top-k 5
```

## Running Tests

```powershell
dotnet test
```
