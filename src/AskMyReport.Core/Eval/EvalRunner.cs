using AskMyReport.Core.Generation;
using AskMyReport.Core.Models;
using AskMyReport.Core.Retrieval;

namespace AskMyReport.Core.Eval;

public sealed record EvalArm(
    string Label,
    string Strategy,
    IRetriever Retriever);

public sealed record QuestionEvalResult(
    TestQuestion Question,
    string ArmLabel,
    IReadOnlyList<ScoredChunk> Retrieved,
    int? FirstHitRank,
    AnswerResult Answer,
    JudgeResult? Judge);

public sealed record EvalReport(
    DateTimeOffset GeneratedAt,
    int TopK,
    IReadOnlyList<ChunkStats> ChunkStats,
    IReadOnlyList<EvalArm> Arms,
    IReadOnlyList<TestQuestion> Questions,
    IReadOnlyList<QuestionEvalResult> Results);

public sealed class EvalRunner
{
    private readonly LlmAnswerer _answerer;
    private readonly LlmJudge? _judge;

    public EvalRunner(LlmAnswerer answerer, LlmJudge? judge = null)
    {
        _answerer = answerer ?? throw new ArgumentNullException(nameof(answerer));
        _judge = judge;
    }

    public async Task<EvalReport> RunAsync(
        IReadOnlyList<TestQuestion> questions,
        IReadOnlyList<EvalArm> arms,
        IReadOnlyList<ChunkStats> chunkStats,
        int topK = 5,
        bool runJudge = true,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(questions);
        ArgumentNullException.ThrowIfNull(arms);
        ArgumentNullException.ThrowIfNull(chunkStats);
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK));
        }

        var results = new List<QuestionEvalResult>(questions.Count * arms.Count);

        foreach (var arm in arms)
        {
            foreach (var q in questions)
            {
                ct.ThrowIfCancellationRequested();
                onProgress?.Invoke($"[{arm.Label}] {q.Id}: {q.Question}");

                var retrieved = await arm.Retriever.RetrieveAsync(q.Question, topK, ct).ConfigureAwait(false);
                int? firstHitRank = FindFirstEvidenceRank(retrieved, q.EvidenceContains);

                var answer = await _answerer.AnswerAsync(q.Question, retrieved, ct).ConfigureAwait(false);

                JudgeResult? judgeResult = null;
                if (runJudge && _judge is not null)
                {
                    judgeResult = await _judge.GradeAsync(q.Question, q.GoldAnswer, answer.Answer, ct).ConfigureAwait(false);
                }

                results.Add(new QuestionEvalResult(
                    Question: q,
                    ArmLabel: arm.Label,
                    Retrieved: retrieved,
                    FirstHitRank: firstHitRank,
                    Answer: answer,
                    Judge: judgeResult));
            }
        }

        return new EvalReport(
            GeneratedAt: DateTimeOffset.UtcNow,
            TopK: topK,
            ChunkStats: chunkStats,
            Arms: arms,
            Questions: questions,
            Results: results);
    }

    internal static int? FindFirstEvidenceRank(IReadOnlyList<ScoredChunk> retrieved, string? evidenceContains)
    {
        if (string.IsNullOrWhiteSpace(evidenceContains))
        {
            return null;
        }

        for (int i = 0; i < retrieved.Count; i++)
        {
            if (retrieved[i].Chunk.Text.Contains(evidenceContains, StringComparison.OrdinalIgnoreCase))
            {
                return retrieved[i].Rank > 0 ? retrieved[i].Rank : i + 1;
            }
        }

        return null;
    }
}
