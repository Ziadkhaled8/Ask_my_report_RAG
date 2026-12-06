using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Generation;

public enum JudgeVerdict
{
    Correct,
    Partial,
    Wrong
}

public sealed record JudgeResult(JudgeVerdict Verdict, string Rationale)
{
    public string VerdictLabel => Verdict switch
    {
        JudgeVerdict.Correct => "correct",
        JudgeVerdict.Partial => "partial",
        _ => "wrong"
    };
}

public sealed class LlmJudge
{
    private const string SystemPrompt = """
        You are an impartial evaluator grading a RAG system's answer against a gold reference answer.
        Return ONLY valid JSON with two keys:
        {"verdict": "correct" | "partial" | "wrong", "rationale": "one short sentence"}

        Rules:
        - "correct": The candidate answer states the key facts of the gold answer accurately (or correctly states "not found in the document" when the gold answer says it is not in the document).
        - "partial": The candidate answer captures part of the gold answer or is vague/incomplete without being outright false.
        - "wrong": The candidate answer is factually wrong, misses the gold answer completely, hallucinates, or falsely claims "not found" when the answer exists (or vice versa).
        """;

    private readonly IChatClient _chatClient;

    public LlmJudge(IChatClient chatClient)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    }

    public async Task<JudgeResult> GradeAsync(
        string question,
        string goldAnswer,
        string candidateAnswer,
        CancellationToken ct = default)
    {
        string userMessage = $"""
            Question: {question}
            Gold answer: {goldAnswer}
            Candidate answer: {candidateAnswer}
            """;

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, userMessage)
        };

        var options = new ChatOptions { Temperature = 0f };
        var response = await _chatClient.GetResponseAsync(messages, options, ct).ConfigureAwait(false);
        return ParseJudgeResponse(response.Text);
    }

    internal static JudgeResult ParseJudgeResponse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new JudgeResult(JudgeVerdict.Wrong, "Empty judge response.");
        }

        string trimmed = raw.Trim();
        int jsonStart = trimmed.IndexOf('{');
        int jsonEnd = trimmed.LastIndexOf('}');
        if (jsonStart >= 0 && jsonEnd > jsonStart)
        {
            string jsonSlice = trimmed[jsonStart..(jsonEnd + 1)];
            try
            {
                using var doc = JsonDocument.Parse(jsonSlice);
                string? verdictStr = doc.RootElement.TryGetProperty("verdict", out var vProp) ? vProp.GetString() : null;
                string rationale = doc.RootElement.TryGetProperty("rationale", out var rProp) ? (rProp.GetString() ?? string.Empty) : string.Empty;
                return new JudgeResult(ParseVerdict(verdictStr), rationale);
            }
            catch (JsonException)
            {
                // Fall back to text scan below
            }
        }

        return new JudgeResult(ParseVerdict(trimmed), trimmed);
    }

    private static JudgeVerdict ParseVerdict(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return JudgeVerdict.Wrong;
        }

        if (value.Contains("partial", StringComparison.OrdinalIgnoreCase))
        {
            return JudgeVerdict.Partial;
        }

        if (value.Contains("correct", StringComparison.OrdinalIgnoreCase))
        {
            return JudgeVerdict.Correct;
        }

        return JudgeVerdict.Wrong;
    }
}
