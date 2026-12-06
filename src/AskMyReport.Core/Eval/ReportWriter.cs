using System.Globalization;
using System.Text;
using AskMyReport.Core.Generation;

namespace AskMyReport.Core.Eval;

public static class ReportWriter
{
    public static string FormatMarkdown(EvalReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        var lookup = report.Results.ToDictionary(
            r => (r.Question.Id, r.ArmLabel),
            r => r);

        sb.AppendLine("# Ask My Report — Evaluation Results");
        sb.AppendLine();
        sb.AppendLine($"Generated: `{report.GeneratedAt:yyyy-MM-dd HH:mm:ss 'UTC'}` | `top-k = {report.TopK}` | Questions: `{report.Questions.Count}`");
        sb.AppendLine();

        // 1. Chunk stats table
        sb.AppendLine("## 1. Chunk Stats");
        sb.AppendLine();
        sb.AppendLine("| Strategy | Chunks | Min Chars | Avg Chars | Max Chars | Total Chars |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|");
        foreach (var s in report.ChunkStats)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {s.Strategy} | {s.Count} | {s.MinChars} | {s.AvgChars:F1} | {s.MaxChars} | {s.TotalChars} |"));
        }
        sb.AppendLine();

        // 2. Retrieval table
        sb.AppendLine("## 2. Retrieval (Rank of First Correct Chunk)");
        sb.AppendLine();
        AppendHeaderRow(sb, ["ID", "Category", .. report.Arms.Select(a => a.Label)]);
        foreach (var q in report.Questions)
        {
            var cells = new List<string> { q.Id, q.Category };
            foreach (var arm in report.Arms)
            {
                var r = lookup[(q.Id, arm.Label)];
                if (string.IsNullOrWhiteSpace(q.EvidenceContains))
                {
                    cells.Add("n/a");
                }
                else
                {
                    cells.Add(r.FirstHitRank.HasValue ? r.FirstHitRank.Value.ToString(CultureInfo.InvariantCulture) : "miss");
                }
            }
            AppendDataRow(sb, cells);
        }

        // Hit@1 and Hit@K summary rows
        var answerableQuestions = report.Questions.Where(q => !string.IsNullOrWhiteSpace(q.EvidenceContains)).ToList();
        if (answerableQuestions.Count > 0)
        {
            var hit1Row = new List<string> { "**Hit@1**", "-" };
            var hitKRow = new List<string> { $"**Hit@{report.TopK}**", "-" };

            foreach (var arm in report.Arms)
            {
                int hit1 = answerableQuestions.Count(q => lookup[(q.Id, arm.Label)].FirstHitRank == 1);
                int hitK = answerableQuestions.Count(q => lookup[(q.Id, arm.Label)].FirstHitRank is not null);
                hit1Row.Add(string.Create(CultureInfo.InvariantCulture, $"{hit1}/{answerableQuestions.Count} ({100.0 * hit1 / answerableQuestions.Count:F0}%)"));
                hitKRow.Add(string.Create(CultureInfo.InvariantCulture, $"{hitK}/{answerableQuestions.Count} ({100.0 * hitK / answerableQuestions.Count:F0}%)"));
            }

            AppendDataRow(sb, hit1Row);
            AppendDataRow(sb, hitKRow);
        }
        sb.AppendLine();

        // 3. Answer table
        sb.AppendLine("## 3. Answer Quality");
        sb.AppendLine();
        AppendHeaderRow(sb, ["ID", "Category", .. report.Arms.Select(a => a.Label)]);
        foreach (var q in report.Questions)
        {
            var cells = new List<string> { q.Id, q.Category };
            foreach (var arm in report.Arms)
            {
                var r = lookup[(q.Id, arm.Label)];
                cells.Add(r.Judge?.VerdictLabel ?? "ungraded");
            }
            AppendDataRow(sb, cells);
        }

        var accuracyRow = new List<string> { "**Accuracy**", "-" };
        var tokenRow = new List<string> { "**Total Tokens**", "-" };
        foreach (var arm in report.Arms)
        {
            var armResults = report.Questions.Select(q => lookup[(q.Id, arm.Label)]).ToList();
            int graded = armResults.Count(r => r.Judge is not null);
            if (graded > 0)
            {
                int correct = armResults.Count(r => r.Judge?.Verdict == JudgeVerdict.Correct);
                accuracyRow.Add(string.Create(CultureInfo.InvariantCulture, $"{correct}/{graded} ({100.0 * correct / graded:F0}%)"));
            }
            else
            {
                accuracyRow.Add("ungraded");
            }

            long totalTokens = armResults.Sum(r => r.Answer.TotalTokens ?? ((r.Answer.InputTokens ?? 0) + (r.Answer.OutputTokens ?? 0)));
            tokenRow.Add(totalTokens > 0 ? totalTokens.ToString(CultureInfo.InvariantCulture) : "n/a");
        }
        AppendDataRow(sb, accuracyRow);
        AppendDataRow(sb, tokenRow);
        sb.AppendLine();

        // 4. Failure / Miss notes
        sb.AppendLine("## 4. Failure Notes");
        sb.AppendLine();
        var failures = report.Results
            .Where(r => r.Judge?.Verdict is JudgeVerdict.Wrong or JudgeVerdict.Partial
                || (!string.IsNullOrWhiteSpace(r.Question.EvidenceContains) && r.FirstHitRank is null))
            .ToList();

        if (failures.Count == 0)
        {
            sb.AppendLine("No retrieval misses or wrong/partial answers recorded.");
        }
        else
        {
            foreach (var f in failures)
            {
                string verdict = f.Judge?.VerdictLabel ?? "ungraded";
                string hit = string.IsNullOrWhiteSpace(f.Question.EvidenceContains)
                    ? "n/a"
                    : (f.FirstHitRank?.ToString(CultureInfo.InvariantCulture) ?? "miss");

                sb.AppendLine($"### {f.Question.Id} ({f.ArmLabel}) — retrieval: `{hit}`, verdict: `{verdict}`");
                sb.AppendLine();
                sb.AppendLine($"- **Question:** {f.Question.Question}");
                sb.AppendLine($"- **Gold Answer:** {f.Question.GoldAnswer}");
                sb.AppendLine($"- **Model Answer:** {SingleLine(f.Answer.Answer)}");
                if (!string.IsNullOrWhiteSpace(f.Judge?.Rationale))
                {
                    sb.AppendLine($"- **Judge Rationale:** {SingleLine(f.Judge.Rationale)}");
                }

                if (f.Retrieved.Count > 0)
                {
                    sb.AppendLine("- **Top Retrieved Chunks:**");
                    foreach (var chunk in f.Retrieved.Take(3))
                    {
                        string heading = string.IsNullOrWhiteSpace(chunk.Chunk.Heading) ? "-" : chunk.Chunk.Heading;
                        string preview = Truncate(SingleLine(chunk.Chunk.Text), 160);
                        sb.AppendLine(string.Create(
                            CultureInfo.InvariantCulture,
                            $"  - Rank {chunk.Rank} (`{chunk.Chunk.Id}`, score `{chunk.Score:F4}`, heading `{heading}`): {preview}"));
                    }
                }
                sb.AppendLine();
            }
        }

        // 5. Conclusions section for hand-written notes
        sb.AppendLine("## 5. Conclusions");
        sb.AppendLine();
        sb.AppendLine("> Fill in your hand-written observations after reviewing the tables and failure notes above.");
        sb.AppendLine();
        sb.AppendLine("- **Did structure-based chunks fall for the trap, or did the heading prefix help?** ");
        sb.AppendLine("- **Did semantic chunking earn its extra embedding cost?** ");
        sb.AppendLine("- **Did overlap fix the boundary / multi-chunk question?** ");
        sb.AppendLine("- **Did hybrid search (BM25 + RRF) fix anything vectors missed, and did it break anything?** ");

        return sb.ToString();
    }

    public static async Task WriteAsync(string outputPath, EvalReport report, CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string markdown = FormatMarkdown(report);
        await File.WriteAllTextAsync(outputPath, markdown, Encoding.UTF8, ct).ConfigureAwait(false);
    }

    private static void AppendHeaderRow(StringBuilder sb, IReadOnlyList<string> headers)
    {
        sb.AppendLine("| " + string.Join(" | ", headers) + " |");
        sb.AppendLine("|" + string.Join("|", headers.Select((_, i) => i < 2 ? "---" : "---:")) + "|");
    }

    private static void AppendDataRow(StringBuilder sb, IReadOnlyList<string> cells)
    {
        sb.AppendLine("| " + string.Join(" | ", cells.Select(EscapeCell)) + " |");
    }

    private static string EscapeCell(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string SingleLine(string value) =>
        value.Replace("\r\n", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Trim();

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen] + "...";
}
