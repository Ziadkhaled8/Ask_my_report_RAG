using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Ai;

/// <summary>
/// Decorator over <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> that caches embeddings
/// by SHA-256(model + text) in memory and optionally in a SQLite file so repeated runs avoid re-paying.
/// </summary>
public sealed class CachingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _inner;
    private readonly string _modelKey;
    private readonly string? _cacheDbPath;
    private readonly ConcurrentDictionary<string, float[]> _memoryCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _dbLock = new(1, 1);
    private bool _dbInitialized;

    public CachingEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        string modelKey,
        string? cacheDbPath = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _modelKey = string.IsNullOrWhiteSpace(modelKey) ? "default" : modelKey;
        _cacheDbPath = cacheDbPath;
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values as IList<string> ?? values.ToList();
        if (inputs.Count == 0)
        {
            return new GeneratedEmbeddings<Embedding<float>>([]);
        }

        string effectiveModel = options?.ModelId ?? _modelKey;
        string? inputType = options?.AdditionalProperties is not null &&
            options.AdditionalProperties.TryGetValue("input_type", out object? rawInputType)
            ? rawInputType?.ToString()
            : null;
        string modelScope = string.IsNullOrWhiteSpace(inputType)
            ? effectiveModel
            : $"{effectiveModel}:{inputType}";
        var results = new Embedding<float>?[inputs.Count];
        var missingIndices = new List<int>();
        var missingKeys = new List<string>();
        var missingTexts = new List<string>();
        var keyByIndex = new string[inputs.Count];

        if (_cacheDbPath is not null)
        {
            await EnsureDbInitializedAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int i = 0; i < inputs.Count; i++)
        {
            string text = inputs[i] ?? string.Empty;
            string key = ComputeCacheKey(modelScope, text);
            keyByIndex[i] = key;

            if (_memoryCache.TryGetValue(key, out float[]? cached))
            {
                results[i] = new Embedding<float>(cached);
                continue;
            }

            missingIndices.Add(i);
            missingKeys.Add(key);
            missingTexts.Add(text);
        }

        // Check SQLite cache for anything missed in memory
        if (missingIndices.Count > 0 && _cacheDbPath is not null)
        {
            var dbHits = await LoadFromDbAsync(missingKeys, cancellationToken).ConfigureAwait(false);
            var stillMissingIndices = new List<int>();
            var stillMissingKeys = new List<string>();
            var stillMissingTexts = new List<string>();

            for (int m = 0; m < missingIndices.Count; m++)
            {
                int idx = missingIndices[m];
                string key = missingKeys[m];
                if (dbHits.TryGetValue(key, out float[]? vec))
                {
                    _memoryCache[key] = vec;
                    results[idx] = new Embedding<float>(vec);
                }
                else
                {
                    stillMissingIndices.Add(idx);
                    stillMissingKeys.Add(key);
                    stillMissingTexts.Add(missingTexts[m]);
                }
            }

            missingIndices = stillMissingIndices;
            missingKeys = stillMissingKeys;
            missingTexts = stillMissingTexts;
        }

        // Generate any remaining misses (deduplicating identical texts within the same batch)
        if (missingIndices.Count > 0)
        {
            var uniqueTexts = new List<string>();
            var uniqueKeys = new List<string>();
            var keyToUniqueIdx = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int m = 0; m < missingIndices.Count; m++)
            {
                string key = missingKeys[m];
                if (!keyToUniqueIdx.ContainsKey(key))
                {
                    keyToUniqueIdx[key] = uniqueTexts.Count;
                    uniqueTexts.Add(missingTexts[m]);
                    uniqueKeys.Add(key);
                }
            }

            var generated = await _inner.GenerateAsync(uniqueTexts, options, cancellationToken).ConfigureAwait(false);
            if (generated.Count != uniqueTexts.Count)
            {
                throw new InvalidOperationException(
                    $"Expected {uniqueTexts.Count} embeddings from inner generator, but received {generated.Count}.");
            }

            var toPersist = new List<(string Key, float[] Vector)>(uniqueTexts.Count);
            for (int u = 0; u < uniqueTexts.Count; u++)
            {
                float[] vec = generated[u].Vector.ToArray();
                string key = uniqueKeys[u];
                _memoryCache[key] = vec;
                toPersist.Add((key, vec));
            }

            if (_cacheDbPath is not null)
            {
                await SaveToDbAsync(toPersist, cancellationToken).ConfigureAwait(false);
            }

            for (int m = 0; m < missingIndices.Count; m++)
            {
                int idx = missingIndices[m];
                string key = missingKeys[m];
                results[idx] = new Embedding<float>(_memoryCache[key]);
            }
        }

        var output = new GeneratedEmbeddings<Embedding<float>>(results.Length);
        for (int i = 0; i < results.Length; i++)
        {
            output.Add(results[i]!);
        }
        return output;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return _inner.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        _dbLock.Dispose();
        _inner.Dispose();
    }

    internal static string ComputeCacheKey(string model, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes($"{model}\0{text}");
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private async Task EnsureDbInitializedAsync(CancellationToken ct)
    {
        if (_dbInitialized || _cacheDbPath is null)
        {
            return;
        }

        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_dbInitialized)
            {
                return;
            }

            string? dir = Path.GetDirectoryName(_cacheDbPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using var conn = new SqliteConnection($"Data Source={_cacheDbPath}");
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS embedding_cache (
                    key TEXT PRIMARY KEY,
                    vector BLOB NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _dbInitialized = true;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private async Task<Dictionary<string, float[]>> LoadFromDbAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        var result = new Dictionary<string, float[]>(StringComparer.Ordinal);
        if (_cacheDbPath is null || keys.Count == 0)
        {
            return result;
        }

        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection($"Data Source={_cacheDbPath}");
            await conn.OpenAsync(ct).ConfigureAwait(false);

            // Query in chunks to stay well below SQLite's parameter limit
            const int batchSize = 500;
            for (int offset = 0; offset < keys.Count; offset += batchSize)
            {
                int count = Math.Min(batchSize, keys.Count - offset);
                await using var cmd = conn.CreateCommand();
                var paramNames = new string[count];
                for (int i = 0; i < count; i++)
                {
                    paramNames[i] = $"@k{i}";
                    cmd.Parameters.AddWithValue(paramNames[i], keys[offset + i]);
                }

                cmd.CommandText = $"SELECT key, vector FROM embedding_cache WHERE key IN ({string.Join(", ", paramNames)});";
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    string key = reader.GetString(0);
                    byte[] blob = (byte[])reader[1];
                    result[key] = BytesToFloats(blob);
                }
            }
        }
        finally
        {
            _dbLock.Release();
        }

        return result;
    }

    private async Task SaveToDbAsync(IReadOnlyList<(string Key, float[] Vector)> items, CancellationToken ct)
    {
        if (_cacheDbPath is null || items.Count == 0)
        {
            return;
        }

        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection($"Data Source={_cacheDbPath}");
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO embedding_cache (key, vector) VALUES (@key, @vector);";
            var keyParam = cmd.Parameters.Add("@key", SqliteType.Text);
            var vecParam = cmd.Parameters.Add("@vector", SqliteType.Blob);

            foreach (var (key, vector) in items)
            {
                keyParam.Value = key;
                vecParam.Value = FloatsToBytes(vector);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private static byte[] FloatsToBytes(float[] floats) =>
        MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();

    private static float[] BytesToFloats(byte[] bytes) =>
        MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray();
}
