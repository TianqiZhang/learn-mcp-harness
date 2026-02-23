using System.Text.Json.Serialization;

internal sealed record HarnessQuestion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("expected_keywords")] IReadOnlyList<string> ExpectedKeywords);

internal sealed record QuestionRunResult(
    string Mode,
    string QuestionId,
    string Question,
    string Response,
    string? Error,
    long DurationMs,
    int WordCount,
    int LearnLinkCount,
    double KeywordCoverage,
    bool LooksLikeRawToolDump,
    int HeuristicScore,
    int? JudgeScore,
    int HybridScore,
    string? JudgeNotes,
    long? InputTokenCount,
    long? OutputTokenCount,
    long? TotalTokenCount,
    long? CachedInputTokenCount,
    long? ReasoningTokenCount);

internal sealed record QuestionComparison(
    string QuestionId,
    string Question,
    QuestionRunResult Direct,
    QuestionRunResult Scripted,
    string Winner);

internal sealed record HarnessReport(
    DateTimeOffset ExecutedAtUtc,
    string Model,
    string Provider,
    string LearnMcpEndpoint,
    IReadOnlyList<QuestionComparison> Comparisons)
{
    public int DirectWins => Comparisons.Count(x => x.Winner == "direct_learn_mcp");

    public int ScriptedWins => Comparisons.Count(x => x.Winner == "javascript_orchestrator");

    public int Ties => Comparisons.Count(x => x.Winner == "tie");

    public long DirectInputTokens => Comparisons.Sum(x => x.Direct.InputTokenCount ?? 0);

    public long DirectOutputTokens => Comparisons.Sum(x => x.Direct.OutputTokenCount ?? 0);

    public long DirectTotalTokens => Comparisons.Sum(x => x.Direct.TotalTokenCount ?? 0);

    public int DirectUsageReportedCount => Comparisons.Count(x =>
        x.Direct.InputTokenCount.HasValue
        || x.Direct.OutputTokenCount.HasValue
        || x.Direct.TotalTokenCount.HasValue);

    public long ScriptedInputTokens => Comparisons.Sum(x => x.Scripted.InputTokenCount ?? 0);

    public long ScriptedOutputTokens => Comparisons.Sum(x => x.Scripted.OutputTokenCount ?? 0);

    public long ScriptedTotalTokens => Comparisons.Sum(x => x.Scripted.TotalTokenCount ?? 0);

    public int ScriptedUsageReportedCount => Comparisons.Count(x =>
        x.Scripted.InputTokenCount.HasValue
        || x.Scripted.OutputTokenCount.HasValue
        || x.Scripted.TotalTokenCount.HasValue);
}
