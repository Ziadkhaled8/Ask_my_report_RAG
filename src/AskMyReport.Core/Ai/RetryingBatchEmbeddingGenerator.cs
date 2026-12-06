using System.ClientModel;
using System.Net;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Ai;

/// <summary>
/// Batches embedding requests and retries transient HTTP 429 / 5xx failures with exponential backoff.
/// </summary>
public sealed class RetryingBatchEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _inner;
    private readonly int _batchSize;
    private readonly int _maxRetries;

    public RetryingBatchEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        int batchSize = 32,
        int maxRetries = 4)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _batchSize = batchSize > 0 ? batchSize : 32;
        _maxRetries = maxRetries >= 0 ? maxRetries : 4;
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var list = values as IReadOnlyList<string> ?? values.ToList();
        if (list.Count == 0)
        {
            return new GeneratedEmbeddings<Embedding<float>>([]);
        }

        var combined = new GeneratedEmbeddings<Embedding<float>>(list.Count);
        long? totalInputTokens = null;
        long? totalOutputTokens = null;
        long? totalTokens = null;

        for (int offset = 0; offset < list.Count; offset += _batchSize)
        {
            int count = Math.Min(_batchSize, list.Count - offset);
            var batch = list.Skip(offset).Take(count).ToList();
            var generated = await ExecuteWithRetryAsync(batch, options, cancellationToken).ConfigureAwait(false);
            foreach (var item in generated)
            {
                combined.Add(item);
            }

            if (generated.Usage is not null)
            {
                if (generated.Usage.InputTokenCount is long inp)
                {
                    totalInputTokens = (totalInputTokens ?? 0) + inp;
                }
                if (generated.Usage.OutputTokenCount is long outp)
                {
                    totalOutputTokens = (totalOutputTokens ?? 0) + outp;
                }
                if (generated.Usage.TotalTokenCount is long tot)
                {
                    totalTokens = (totalTokens ?? 0) + tot;
                }
            }
        }

        if (totalInputTokens is not null || totalOutputTokens is not null || totalTokens is not null)
        {
            combined.Usage = new UsageDetails
            {
                InputTokenCount = totalInputTokens,
                OutputTokenCount = totalOutputTokens,
                TotalTokenCount = totalTokens
            };
        }

        return combined;
    }

    private async Task<GeneratedEmbeddings<Embedding<float>>> ExecuteWithRetryAsync(
        IReadOnlyList<string> batch,
        EmbeddingGenerationOptions? options,
        CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await _inner.GenerateAsync(batch, options, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < _maxRetries && IsTransient(ex))
            {
                attempt++;
                double jitterMs = Random.Shared.Next(100, 400);
                TimeSpan delay = TimeSpan.FromMilliseconds(Math.Pow(2, attempt) * 500 + jitterMs);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex)
    {
        if (ex is ClientResultException clientEx)
        {
            return clientEx.Status == 429 || clientEx.Status >= 500 || clientEx.Status == 0;
        }

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode is null)
            {
                return true;
            }

            int code = (int)httpEx.StatusCode.Value;
            return code == (int)HttpStatusCode.TooManyRequests || code >= 500;
        }

        return ex.InnerException is not null && IsTransient(ex.InnerException);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return _inner.GetService(serviceType, serviceKey);
    }

    public void Dispose() => _inner.Dispose();
}
