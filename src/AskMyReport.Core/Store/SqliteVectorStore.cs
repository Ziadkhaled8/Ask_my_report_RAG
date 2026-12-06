using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AskMyReport.Core.Models;
using Microsoft.Data.Sqlite;

namespace AskMyReport.Core.Store;

public sealed partial class SqliteVectorStore : IVectorStore
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "did", "do", "does",
        "for", "from", "had", "has", "have", "how", "in", "is", "it", "its",
        "of", "on", "or", "that", "the", "this", "to", "was", "were", "what",
        "when", "where", "which", "who", "why", "will", "with"
    };

    private readonly string _dbPath;
    private readonly string _strategy;
    private bool _initialized;

    public SqliteVectorStore(string dbPath, string strategy)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(dbPath));
        }

        _dbPath = dbPath;
        _strategy = strategy;
    }

    public string DbPath => _dbPath;

    public async Task ResetAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM chunks;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task AddAsync(IReadOnlyList<Chunk> chunks, float[][] embeddings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(embeddings);
        if (chunks.Count != embeddings.Length)
        {
            throw new ArgumentException("Chunks and embeddings counts must match.");
        }

        if (chunks.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO chunks (id, strategy, ordinal, heading, text, start_char, end_char, embedding)
            VALUES (@id, @strategy, @ordinal, @heading, @text, @start_char, @end_char, @embedding);
            """;

        var pId = cmd.Parameters.Add("@id", SqliteType.Text);
        var pStrategy = cmd.Parameters.Add("@strategy", SqliteType.Text);
        var pOrdinal = cmd.Parameters.Add("@ordinal", SqliteType.Integer);
        var pHeading = cmd.Parameters.Add("@heading", SqliteType.Text);
        var pText = cmd.Parameters.Add("@text", SqliteType.Text);
        var pStart = cmd.Parameters.Add("@start_char", SqliteType.Integer);
        var pEnd = cmd.Parameters.Add("@end_char", SqliteType.Integer);
        var pEmb = cmd.Parameters.Add("@embedding", SqliteType.Blob);

        for (int i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            float[] normalized = Normalize(embeddings[i]);

            pId.Value = chunk.Id;
            pStrategy.Value = string.IsNullOrEmpty(chunk.Strategy) ? _strategy : chunk.Strategy;
            pOrdinal.Value = chunk.Ordinal;
            pHeading.Value = (object?)chunk.Heading ?? DBNull.Value;
            pText.Value = chunk.Text;
            pStart.Value = chunk.StartChar;
            pEnd.Value = chunk.EndChar;
            pEmb.Value = FloatsToBytes(normalized);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScoredChunk>> SearchAsync(
        float[] queryEmbedding,
        int topK,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK must be positive.");
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        float[] normalizedQuery = Normalize(queryEmbedding);
        var candidates = new List<(Chunk Chunk, double Score)>();

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, strategy, ordinal, heading, text, start_char, end_char, embedding FROM chunks;";

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var chunk = new Chunk(
                Id: reader.GetString(0),
                Strategy: reader.GetString(1),
                Ordinal: reader.GetInt32(2),
                Heading: reader.IsDBNull(3) ? null : reader.GetString(3),
                Text: reader.GetString(4),
                StartChar: reader.GetInt32(5),
                EndChar: reader.GetInt32(6));

            byte[] blob = (byte[])reader[7];
            ReadOnlySpan<float> vec = MemoryMarshal.Cast<byte, float>(blob.AsSpan());
            double score = vec.Length == normalizedQuery.Length
                ? TensorPrimitives.Dot(normalizedQuery, vec)
                : 0.0;

            candidates.Add((chunk, score));
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Chunk.Ordinal)
            .Take(topK)
            .Select((c, idx) => new ScoredChunk(c.Chunk, c.Score, idx + 1))
            .ToList();
    }

    public async Task<IReadOnlyList<ScoredChunk>> SearchBm25Async(
        string query,
        int topK,
        CancellationToken ct = default)
    {
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK must be positive.");
        }

        string ftsQuery = BuildFts5Query(query);
        if (string.IsNullOrEmpty(ftsQuery))
        {
            return [];
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        var results = new List<ScoredChunk>();
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.id, c.strategy, c.ordinal, c.heading, c.text, c.start_char, c.end_char, bm25(chunks_fts) AS rank_score
            FROM chunks_fts
            JOIN chunks c ON c.rowid = chunks_fts.rowid
            WHERE chunks_fts MATCH @query
            ORDER BY rank_score ASC, c.ordinal ASC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@query", ftsQuery);
        cmd.Parameters.AddWithValue("@limit", topK);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        int rank = 1;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var chunk = new Chunk(
                Id: reader.GetString(0),
                Strategy: reader.GetString(1),
                Ordinal: reader.GetInt32(2),
                Heading: reader.IsDBNull(3) ? null : reader.GetString(3),
                Text: reader.GetString(4),
                StartChar: reader.GetInt32(5),
                EndChar: reader.GetInt32(6));

            // SQLite FTS5 bm25() returns negative scores (more negative = better match); negate so higher is better
            double score = -reader.GetDouble(7);
            results.Add(new ScoredChunk(chunk, score, rank++));
        }

        return results;
    }

    public async Task<IReadOnlyList<Chunk>> GetChunksAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        var chunks = new List<Chunk>();
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, strategy, ordinal, heading, text, start_char, end_char FROM chunks ORDER BY ordinal ASC;";

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            chunks.Add(new Chunk(
                Id: reader.GetString(0),
                Strategy: reader.GetString(1),
                Ordinal: reader.GetInt32(2),
                Heading: reader.IsDBNull(3) ? null : reader.GetString(3),
                Text: reader.GetString(4),
                StartChar: reader.GetInt32(5),
                EndChar: reader.GetInt32(6)));
        }

        return chunks;
    }

    internal static string BuildFts5Query(string rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return string.Empty;
        }

        var tokens = TokenRegex()
            .Matches(rawQuery)
            .Select(m => m.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        var nonStop = tokens.Where(t => !StopWords.Contains(t)).ToList();
        var effective = nonStop.Count > 0 ? nonStop : tokens;

        return string.Join(" OR ", effective.Select(t => $"\"{t.Replace("\"", "\"\"")}\""));
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_initialized)
        {
            return;
        }

        string? dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS chunks (
                id         TEXT PRIMARY KEY,
                strategy   TEXT NOT NULL,
                ordinal    INTEGER NOT NULL,
                heading    TEXT,
                text       TEXT NOT NULL,
                start_char INTEGER NOT NULL DEFAULT 0,
                end_char   INTEGER NOT NULL DEFAULT 0,
                embedding  BLOB NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS chunks_fts USING fts5(
                text,
                content='chunks',
                content_rowid='rowid'
            );

            CREATE TRIGGER IF NOT EXISTS chunks_ai AFTER INSERT ON chunks BEGIN
                INSERT INTO chunks_fts(rowid, text) VALUES (new.rowid, new.text);
            END;

            CREATE TRIGGER IF NOT EXISTS chunks_ad AFTER DELETE ON chunks BEGIN
                INSERT INTO chunks_fts(chunks_fts, rowid, text) VALUES('delete', old.rowid, old.text);
            END;

            CREATE TRIGGER IF NOT EXISTS chunks_au AFTER UPDATE ON chunks BEGIN
                INSERT INTO chunks_fts(chunks_fts, rowid, text) VALUES('delete', old.rowid, old.text);
                INSERT INTO chunks_fts(rowid, text) VALUES (new.rowid, new.text);
            END;
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        _initialized = true;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private static float[] Normalize(float[] vector)
    {
        if (vector.Length == 0)
        {
            return [];
        }

        float norm = TensorPrimitives.Norm(vector);
        if (norm == 0f)
        {
            return (float[])vector.Clone();
        }

        var result = new float[vector.Length];
        TensorPrimitives.Divide(vector, norm, result);
        return result;
    }

    private static byte[] FloatsToBytes(float[] floats) =>
        MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();

    [GeneratedRegex(@"[A-Za-z0-9_]+")]
    private static partial Regex TokenRegex();
}
