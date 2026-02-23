using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

internal sealed class HarnessRunner
{
    private static readonly Regex LearnLinkRegex = new(@"https://learn\.microsoft\.com[^\s)\]>]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HarnessConfig _config;
    private readonly IChatClient _chatClient;
    private readonly LearnMcpConnection _learn;
    private readonly IReadOnlyList<HarnessQuestion> _questions;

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
            comparisons.Add(new QuestionComparison(
                QuestionId: question.Id,
                Question: question.Question,
                Direct: direct,
                Scripted: scripted,
                Winner: PickWinner(direct, scripted)));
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
                    $"  -> {result.DurationMs}ms, score={result.HeuristicScore}, links={result.LearnLinkCount}, keywords={result.KeywordCoverage:P0}, tokens(in/out/total)={FormatToken(result.InputTokenCount)}/{FormatToken(result.OutputTokenCount)}/{FormatToken(result.TotalTokenCount)}");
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
            InputTokenCount: usage?.InputTokenCount,
            OutputTokenCount: usage?.OutputTokenCount,
            TotalTokenCount: usage?.TotalTokenCount,
            CachedInputTokenCount: usage?.CachedInputTokenCount,
            ReasoningTokenCount: usage?.ReasoningTokenCount);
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
        sb.AppendLine($"- Direct tokens (in/out/total): {report.DirectInputTokens}/{report.DirectOutputTokens}/{report.DirectTotalTokens} (usage reported for {report.DirectUsageReportedCount}/{report.Comparisons.Count} questions)");
        sb.AppendLine($"- Scripted tokens (in/out/total): {report.ScriptedInputTokens}/{report.ScriptedOutputTokens}/{report.ScriptedTotalTokens} (usage reported for {report.ScriptedUsageReportedCount}/{report.Comparisons.Count} questions)");
        sb.AppendLine();

        sb.AppendLine("| Question | Winner | Direct (score/ms/tokens in/out/total) | Scripted (score/ms/tokens in/out/total) |");
        sb.AppendLine("|---|---|---:|---:|");
        foreach (var row in report.Comparisons)
        {
            sb.Append("| ")
                .Append(row.QuestionId)
                .Append(" | ")
                .Append(row.Winner)
                .Append(" | ")
                .Append(row.Direct.HeuristicScore)
                .Append(" / ")
                .Append(row.Direct.DurationMs)
                .Append(" / ")
                .Append(FormatToken(row.Direct.InputTokenCount))
                .Append("/")
                .Append(FormatToken(row.Direct.OutputTokenCount))
                .Append("/")
                .Append(FormatToken(row.Direct.TotalTokenCount))
                .Append(" | ")
                .Append(row.Scripted.HeuristicScore)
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
        sb.AppendLine($"- Score: {result.HeuristicScore}");
        sb.AppendLine($"- KeywordCoverage: {result.KeywordCoverage:P0}");
        sb.AppendLine($"- LearnLinkCount: {result.LearnLinkCount}");
        sb.AppendLine($"- LooksLikeRawToolDump: {result.LooksLikeRawToolDump}");
        sb.AppendLine($"- InputTokenCount: {FormatToken(result.InputTokenCount)}");
        sb.AppendLine($"- OutputTokenCount: {FormatToken(result.OutputTokenCount)}");
        sb.AppendLine($"- TotalTokenCount: {FormatToken(result.TotalTokenCount)}");
        sb.AppendLine($"- CachedInputTokenCount: {FormatToken(result.CachedInputTokenCount)}");
        sb.AppendLine($"- ReasoningTokenCount: {FormatToken(result.ReasoningTokenCount)}");

        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            sb.AppendLine($"- Error: {result.Error}");
        }

        sb.AppendLine();
        sb.AppendLine("```text");
        sb.AppendLine(string.IsNullOrWhiteSpace(result.Response) ? "(empty)" : result.Response);
        sb.AppendLine("```");
    }

    private static string FormatToken(long? value) => value?.ToString() ?? "n/a";
}
