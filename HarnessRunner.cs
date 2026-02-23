using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

internal sealed class HarnessRunner
{
    private static readonly Regex LearnLinkRegex = new(@"https://learn\.microsoft\.com[^\s)\]>]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const double HeuristicWeight = 0.30;
    private const double JudgeWeight = 0.70;

    private readonly HarnessConfig _config;
    private readonly IChatClient _chatClient;
    private readonly LearnMcpConnection _learn;
    private readonly IReadOnlyList<HarnessQuestion> _questions;
    private sealed record PairJudgeResult(int DirectScore, int ScriptedScore, string? Notes);

    public HarnessRunner(
        HarnessConfig config,
        IChatClient chatClient,
        LearnMcpConnection learn,
        IReadOnlyList<HarnessQuestion> questions)
    {
        _config = config;
        _chatClient = chatClient;
        _learn = learn;
        _questions = questions;
    }

    public async Task<HarnessReport> RunAsync(CancellationToken cancellationToken = default)
    {
        var directResults = await RunDirectLearnModeAsync(cancellationToken);
        var scriptedResults = await RunJavaScriptOrchestratorModeAsync(cancellationToken);

        var comparisons = new List<QuestionComparison>(_questions.Count);
        foreach (var question in _questions)
        {
            var direct = directResults[question.Id];
            var scripted = scriptedResults[question.Id];
            var (scoredDirect, scoredScripted) = await ApplyHybridScoringAsync(question, direct, scripted, cancellationToken);
            var winner = PickWinner(scoredDirect, scoredScripted);
            Console.WriteLine(
                $"[hybrid] {question.Id}: direct(h/j/h)={scoredDirect.HeuristicScore}/{FormatScore(scoredDirect.JudgeScore)}/{scoredDirect.HybridScore}, scripted(h/j/h)={scoredScripted.HeuristicScore}/{FormatScore(scoredScripted.JudgeScore)}/{scoredScripted.HybridScore}, winner={winner}");
            comparisons.Add(new QuestionComparison(
                QuestionId: question.Id,
                Question: question.Question,
                Direct: scoredDirect,
                Scripted: scoredScripted,
                Winner: winner));
        }

        return new HarnessReport(
            ExecutedAtUtc: DateTimeOffset.UtcNow,
            Model: _config.ModelName,
            Provider: _config.ProviderLabel,
            LearnMcpEndpoint: _config.LearnMcpEndpoint,
            Comparisons: comparisons);
    }

    private async Task<Dictionary<string, QuestionRunResult>> RunDirectLearnModeAsync(CancellationToken cancellationToken)
    {
        var mode = "direct_learn_mcp";
        var directTools = new LearnMcpDirectTools(_learn.ToolMap);

        var agent = _chatClient.AsAIAgent(
            name: mode,
            instructions: HarnessPrompts.DirectLearnMcp,
            tools:
            [
                AIFunctionFactory.Create(directTools.MicrosoftDocsSearchAsync, name: "microsoft_docs_search"),
                AIFunctionFactory.Create(directTools.MicrosoftDocsFetchAsync, name: "microsoft_docs_fetch"),
                AIFunctionFactory.Create(directTools.MicrosoftCodeSampleSearchAsync, name: "microsoft_code_sample_search")
            ]);

        return await RunQuestionsForAgentAsync(agent, mode, cancellationToken);
    }

    private async Task<Dictionary<string, QuestionRunResult>> RunJavaScriptOrchestratorModeAsync(CancellationToken cancellationToken)
    {
        var mode = "javascript_orchestrator";
        var scriptTool = new LearnMcpJavaScriptTool(_learn.ToolMap);

        var agent = _chatClient.AsAIAgent(
            name: mode,
            instructions: HarnessPrompts.JavaScriptOrchestrator,
            tools:
            [
                AIFunctionFactory.Create(scriptTool.LearnMcpJavascriptAsync, name: "learn_mcp_javascript")
            ]);

        return await RunQuestionsForAgentAsync(agent, mode, cancellationToken);
    }

    private async Task<Dictionary<string, QuestionRunResult>> RunQuestionsForAgentAsync(
        AIAgent agent,
        string mode,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, QuestionRunResult>(StringComparer.Ordinal);

        foreach (var question in _questions)
        {
            Console.WriteLine($"[{mode}] {question.Id}: {question.Question}");
            var result = await ExecuteQuestionAsync(agent, mode, question, cancellationToken);
            results[question.Id] = result;

            if (result.Error is null)
            {
                Console.WriteLine(
                    $"  -> {result.DurationMs}ms, heuristic={result.HeuristicScore}, links={result.LearnLinkCount}, keywords={result.KeywordCoverage:P0}, tokens(in/out/total)={FormatToken(result.InputTokenCount)}/{FormatToken(result.OutputTokenCount)}/{FormatToken(result.TotalTokenCount)}");
            }
            else
            {
                Console.WriteLine($"  -> error: {result.Error}");
            }
        }

        var modeResults = results.Values.ToArray();
        var modeInputTokens = modeResults.Sum(x => x.InputTokenCount ?? 0);
        var modeOutputTokens = modeResults.Sum(x => x.OutputTokenCount ?? 0);
        var modeTotalTokens = modeResults.Sum(x => x.TotalTokenCount ?? 0);
        var usageReportedCount = modeResults.Count(x =>
            x.InputTokenCount.HasValue || x.OutputTokenCount.HasValue || x.TotalTokenCount.HasValue);
        Console.WriteLine(
            $"[{mode}] usage summary: questions_with_usage={usageReportedCount}/{modeResults.Length}, tokens(in/out/total)={modeInputTokens}/{modeOutputTokens}/{modeTotalTokens}");
        Console.WriteLine();

        return results;
    }

    private static async Task<QuestionRunResult> ExecuteQuestionAsync(
        AIAgent agent,
        string mode,
        HarnessQuestion question,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var responseText = new StringBuilder();
        var updates = new List<AgentResponseUpdate>();
        string? error = null;
        AgentSession? session = null;

        try
        {
            session = await agent.CreateSessionAsync(cancellationToken);
            await foreach (var update in agent.RunStreamingAsync(
                               [new ChatMessage(ChatRole.User, question.Question)],
                               session)
                               .WithCancellation(cancellationToken))
            {
                updates.Add(update);
                if (!string.IsNullOrWhiteSpace(update.Text))
                {
                    responseText.Append(update.Text);
                }
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            if (session is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }

            sw.Stop();
        }

        var response = responseText.ToString().Trim();
        var usage = TryExtractUsageDetails(updates);
        var wordCount = CountWords(response);
        var learnLinkCount = LearnLinkRegex.Matches(response).Count;
        var keywordCoverage = ComputeKeywordCoverage(response, question.ExpectedKeywords);
        var looksLikeRawToolDump = LooksLikeRawToolDump(response);
        var score = ComputeHeuristicScore(error, wordCount, learnLinkCount, keywordCoverage, looksLikeRawToolDump);

        return new QuestionRunResult(
            Mode: mode,
            QuestionId: question.Id,
            Question: question.Question,
            Response: response,
            Error: error,
            DurationMs: sw.ElapsedMilliseconds,
            WordCount: wordCount,
            LearnLinkCount: learnLinkCount,
            KeywordCoverage: keywordCoverage,
            LooksLikeRawToolDump: looksLikeRawToolDump,
            HeuristicScore: score,
            JudgeScore: null,
            HybridScore: score,
            JudgeNotes: null,
            InputTokenCount: usage?.InputTokenCount,
            OutputTokenCount: usage?.OutputTokenCount,
            TotalTokenCount: usage?.TotalTokenCount,
            CachedInputTokenCount: usage?.CachedInputTokenCount,
            ReasoningTokenCount: usage?.ReasoningTokenCount);
    }

    private async Task<(QuestionRunResult Direct, QuestionRunResult Scripted)> ApplyHybridScoringAsync(
        HarnessQuestion question,
        QuestionRunResult direct,
        QuestionRunResult scripted,
        CancellationToken cancellationToken)
    {
        var judge = await TryJudgePairAsync(question, direct, scripted, cancellationToken);
        var directHybrid = ComputeHybridScore(direct.HeuristicScore, judge?.DirectScore);
        var scriptedHybrid = ComputeHybridScore(scripted.HeuristicScore, judge?.ScriptedScore);

        var scoredDirect = direct with
        {
            JudgeScore = judge?.DirectScore,
            HybridScore = directHybrid,
            JudgeNotes = judge?.Notes
        };

        var scoredScripted = scripted with
        {
            JudgeScore = judge?.ScriptedScore,
            HybridScore = scriptedHybrid,
            JudgeNotes = judge?.Notes
        };

        return (scoredDirect, scoredScripted);
    }

    private async Task<PairJudgeResult?> TryJudgePairAsync(
        HarnessQuestion question,
        QuestionRunResult direct,
        QuestionRunResult scripted,
        CancellationToken cancellationToken)
    {
        var input = new
        {
            question = question.Question,
            expected_keywords = question.ExpectedKeywords,
            direct = new
            {
                error = direct.Error,
                response = direct.Response
            },
            scripted = new
            {
                error = scripted.Error,
                response = scripted.Response
            }
        };

        var userPrompt =
            "Evaluate the two answers and return only JSON with keys direct_score, scripted_score, notes.\n" +
            "Scoring guidance: correctness and grounding matter most; penalize hallucinations, raw payload dumps, and missing key details.\n" +
            "Input:\n" +
            JsonSerializer.Serialize(input, new JsonSerializerOptions { WriteIndented = true });

        try
        {
            var judgeResponse = await _chatClient.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, HarnessPrompts.HybridJudgeScoring),
                    new ChatMessage(ChatRole.User, userPrompt)
                ],
                null,
                cancellationToken);

            var parsed = TryParseJudgeResult(judgeResponse.Text);
            if (parsed is null)
            {
                Console.WriteLine("[hybrid] judge parse failed, falling back to heuristic-only score.");
            }

            return parsed;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[hybrid] judge call failed: {ex.Message}. Falling back to heuristic-only score.");
            return null;
        }
    }

    private static PairJudgeResult? TryParseJudgeResult(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var json = ExtractJsonObject(text);
        if (json is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var direct = TryGetBoundedScore(doc.RootElement, "direct_score");
            var scripted = TryGetBoundedScore(doc.RootElement, "scripted_score");
            if (!direct.HasValue || !scripted.HasValue)
            {
                return null;
            }

            var notes = doc.RootElement.TryGetProperty("notes", out var notesElement)
                        && notesElement.ValueKind == JsonValueKind.String
                ? notesElement.GetString()
                : null;

            return new PairJudgeResult(direct.Value, scripted.Value, notes);
        }
        catch
        {
            return null;
        }
    }

    private static int? TryGetBoundedScore(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        int parsed;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var asInt))
        {
            parsed = asInt;
        }
        else if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var fromString))
        {
            parsed = fromString;
        }
        else
        {
            return null;
        }

        return Math.Clamp(parsed, 0, 100);
    }

    private static string? ExtractJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        return text[start..(end + 1)];
    }

    private static UsageDetails? TryExtractUsageDetails(IReadOnlyList<AgentResponseUpdate> updates)
    {
        if (updates.Count == 0)
        {
            return null;
        }

        try
        {
            return updates.ToAgentResponse().Usage;
        }
        catch
        {
            return null;
        }
    }

    private static int CountWords(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        return text.Split(new[] { ' ', '\n', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static double ComputeKeywordCoverage(string response, IReadOnlyList<string> keywords)
    {
        if (keywords.Count == 0)
        {
            return 1;
        }

        if (string.IsNullOrWhiteSpace(response))
        {
            return 0;
        }

        var hits = keywords.Count(k => response.Contains(k, StringComparison.OrdinalIgnoreCase));
        return (double)hits / keywords.Count;
    }

    private static bool LooksLikeRawToolDump(string response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return false;
        }

        return response.Contains("\"results\":", StringComparison.OrdinalIgnoreCase)
               || response.Contains("\"contentUrl\":", StringComparison.OrdinalIgnoreCase)
               || response.Contains("\"description\":", StringComparison.OrdinalIgnoreCase)
               || response.Contains("```json", StringComparison.OrdinalIgnoreCase);
    }

    private static int ComputeHeuristicScore(
        string? error,
        int wordCount,
        int learnLinkCount,
        double keywordCoverage,
        bool looksLikeRawToolDump)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            return 0;
        }

        var score = 0;
        score += (int)Math.Round(keywordCoverage * 45);
        score += Math.Min(learnLinkCount, 3) * 10;
        score += looksLikeRawToolDump ? 0 : 20;
        score += wordCount is >= 35 and <= 220 ? 15 : 5;
        score += 10;

        return Math.Clamp(score, 0, 100);
    }

    private static int ComputeHybridScore(int heuristicScore, int? judgeScore)
    {
        if (!judgeScore.HasValue)
        {
            return heuristicScore;
        }

        var blended = (heuristicScore * HeuristicWeight) + (judgeScore.Value * JudgeWeight);
        return Math.Clamp((int)Math.Round(blended), 0, 100);
    }

    private static string PickWinner(QuestionRunResult direct, QuestionRunResult scripted)
    {
        if (direct.Error is null && scripted.Error is not null)
        {
            return direct.Mode;
        }

        if (scripted.Error is null && direct.Error is not null)
        {
            return scripted.Mode;
        }

        if (direct.HybridScore > scripted.HybridScore)
        {
            return direct.Mode;
        }

        if (scripted.HybridScore > direct.HybridScore)
        {
            return scripted.Mode;
        }

        if (direct.HeuristicScore > scripted.HeuristicScore)
        {
            return direct.Mode;
        }

        if (scripted.HeuristicScore > direct.HeuristicScore)
        {
            return scripted.Mode;
        }

        if (direct.DurationMs < scripted.DurationMs)
        {
            return direct.Mode;
        }

        if (scripted.DurationMs < direct.DurationMs)
        {
            return scripted.Mode;
        }

        return "tie";
    }

    public static async Task<(string JsonPath, string MarkdownPath)> WriteReportAsync(
        HarnessReport report,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        var runDirectory = Path.Combine(outputDirectory, report.ExecutedAtUtc.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(runDirectory);

        var jsonPath = Path.Combine(runDirectory, "report.json");
        var markdownPath = Path.Combine(runDirectory, "report.md");

        var reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(jsonPath, reportJson, cancellationToken);
        await File.WriteAllTextAsync(markdownPath, BuildMarkdown(report), cancellationToken);

        return (jsonPath, markdownPath);
    }

    private static string BuildMarkdown(HarnessReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Learn MCP Harness Report");
        sb.AppendLine();
        sb.AppendLine($"- Executed (UTC): {report.ExecutedAtUtc:O}");
        sb.AppendLine($"- Provider: {report.Provider}");
        sb.AppendLine($"- Model: {report.Model}");
        sb.AppendLine($"- Learn MCP endpoint: {report.LearnMcpEndpoint}");
        sb.AppendLine($"- Direct wins: {report.DirectWins}");
        sb.AppendLine($"- Scripted wins: {report.ScriptedWins}");
        sb.AppendLine($"- Ties: {report.Ties}");
        sb.AppendLine($"- Scoring: hybrid = {(int)(HeuristicWeight * 100)}% heuristic + {(int)(JudgeWeight * 100)}% LLM judge");
        sb.AppendLine($"- Direct tokens (in/out/total): {report.DirectInputTokens}/{report.DirectOutputTokens}/{report.DirectTotalTokens} (usage reported for {report.DirectUsageReportedCount}/{report.Comparisons.Count} questions)");
        sb.AppendLine($"- Scripted tokens (in/out/total): {report.ScriptedInputTokens}/{report.ScriptedOutputTokens}/{report.ScriptedTotalTokens} (usage reported for {report.ScriptedUsageReportedCount}/{report.Comparisons.Count} questions)");
        sb.AppendLine();

        sb.AppendLine("| Question | Winner | Direct (hybrid[h/j]/ms/tokens in/out/total) | Scripted (hybrid[h/j]/ms/tokens in/out/total) |");
        sb.AppendLine("|---|---|---:|---:|");
        foreach (var row in report.Comparisons)
        {
            sb.Append("| ")
                .Append(row.QuestionId)
                .Append(" | ")
                .Append(row.Winner)
                .Append(" | ")
                .Append(row.Direct.HybridScore)
                .Append(" [")
                .Append(row.Direct.HeuristicScore)
                .Append("/")
                .Append(FormatScore(row.Direct.JudgeScore))
                .Append("]")
                .Append(" / ")
                .Append(row.Direct.DurationMs)
                .Append(" / ")
                .Append(FormatToken(row.Direct.InputTokenCount))
                .Append("/")
                .Append(FormatToken(row.Direct.OutputTokenCount))
                .Append("/")
                .Append(FormatToken(row.Direct.TotalTokenCount))
                .Append(" | ")
                .Append(row.Scripted.HybridScore)
                .Append(" [")
                .Append(row.Scripted.HeuristicScore)
                .Append("/")
                .Append(FormatScore(row.Scripted.JudgeScore))
                .Append("]")
                .Append(" / ")
                .Append(row.Scripted.DurationMs)
                .Append(" / ")
                .Append(FormatToken(row.Scripted.InputTokenCount))
                .Append("/")
                .Append(FormatToken(row.Scripted.OutputTokenCount))
                .Append("/")
                .Append(FormatToken(row.Scripted.TotalTokenCount))
                .AppendLine(" |");
        }

        foreach (var row in report.Comparisons)
        {
            sb.AppendLine();
            sb.AppendLine($"## {row.QuestionId}");
            sb.AppendLine();
            sb.AppendLine($"**Question**: {row.Question}");
            sb.AppendLine();
            sb.AppendLine($"**Winner**: {row.Winner}");
            sb.AppendLine();
            sb.AppendLine("### Direct Learn MCP");
            AppendModeSection(sb, row.Direct);
            sb.AppendLine();
            sb.AppendLine("### JavaScript Orchestrator");
            AppendModeSection(sb, row.Scripted);
        }

        return sb.ToString();
    }

    private static void AppendModeSection(StringBuilder sb, QuestionRunResult result)
    {
        sb.AppendLine($"- DurationMs: {result.DurationMs}");
        sb.AppendLine($"- HybridScore: {result.HybridScore}");
        sb.AppendLine($"- HeuristicScore: {result.HeuristicScore}");
        sb.AppendLine($"- JudgeScore: {FormatScore(result.JudgeScore)}");
        sb.AppendLine($"- KeywordCoverage: {result.KeywordCoverage:P0}");
        sb.AppendLine($"- LearnLinkCount: {result.LearnLinkCount}");
        sb.AppendLine($"- LooksLikeRawToolDump: {result.LooksLikeRawToolDump}");
        sb.AppendLine($"- InputTokenCount: {FormatToken(result.InputTokenCount)}");
        sb.AppendLine($"- OutputTokenCount: {FormatToken(result.OutputTokenCount)}");
        sb.AppendLine($"- TotalTokenCount: {FormatToken(result.TotalTokenCount)}");
        sb.AppendLine($"- CachedInputTokenCount: {FormatToken(result.CachedInputTokenCount)}");
        sb.AppendLine($"- ReasoningTokenCount: {FormatToken(result.ReasoningTokenCount)}");
        if (!string.IsNullOrWhiteSpace(result.JudgeNotes))
        {
            sb.AppendLine($"- JudgeNotes: {result.JudgeNotes}");
        }

        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            sb.AppendLine($"- Error: {result.Error}");
        }

        sb.AppendLine();
        sb.AppendLine("```text");
        sb.AppendLine(string.IsNullOrWhiteSpace(result.Response) ? "(empty)" : result.Response);
        sb.AppendLine("```");
    }

    private static string FormatScore(int? value) => value?.ToString() ?? "n/a";

    private static string FormatToken(long? value) => value?.ToString() ?? "n/a";
}
