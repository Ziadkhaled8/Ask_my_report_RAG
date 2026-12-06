using System.Net;
using System.Text;
using AskMyReport.Core.Models;
using Microsoft.Extensions.AI;

namespace AskMyReport.Core.Generation;

public sealed record AnswerResult(
    string Answer,
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens);

public sealed class LlmAnswerer
{
    private const string SystemPrompt = """
        You are a careful document Q&A assistant.
        Answer the user's question ONLY using the provided <chunk> elements.
        Do not use outside knowledge or extrapolate beyond the chunks.
        Cite supporting chunk ids inline in square brackets (e.g. [structure-0004]).
        If the provided chunks do not contain enough information to answer the question, respond with: "not found in the document".
        """;

    private readonly IChatClient _chatClient;

    public LlmAnswerer(IChatClient chatClient)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    }

    public async Task<AnswerResult> AnswerAsync(
        string question,
        IReadOnlyList<ScoredChunk> chunks,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentNullException.ThrowIfNull(chunks);

        if (chunks.Count == 0)
        {
            return new AnswerResult("not found in the document", 0, 0, 0);
        }

        string userPrompt = BuildUserPrompt(question, chunks);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, userPrompt)
        };

        var options = new ChatOptions
        {
            Temperature = 0f
        };

        var response = await _chatClient.GetResponseAsync(messages, options, ct).ConfigureAwait(false);
        string text = response.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            text = "not found in the document";
        }

        return new AnswerResult(
            Answer: text,
            InputTokens: response.Usage?.InputTokenCount,
            OutputTokens: response.Usage?.OutputTokenCount,
            TotalTokens: response.Usage?.TotalTokenCount);
    }

    internal static string BuildUserPrompt(string question, IReadOnlyList<ScoredChunk> chunks)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Context chunks:");
        foreach (var item in chunks)
        {
            string headingAttr = WebUtility.HtmlEncode(item.Chunk.Heading ?? string.Empty);
            string idAttr = WebUtility.HtmlEncode(item.Chunk.Id);
            sb.AppendLine($"<chunk id=\"{idAttr}\" heading=\"{headingAttr}\">");
            sb.AppendLine(item.Chunk.Text);
            sb.AppendLine("</chunk>");
        }

        sb.AppendLine();
        sb.Append("Question: ");
        sb.AppendLine(question);
        return sb.ToString();
    }
}
