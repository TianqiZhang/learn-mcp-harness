using System.Text.Json;

var config = HarnessConfig.LoadFromEnvironment();
var questionsPath = ResolvePath(config.QuestionsPath);
var outputDirectory = ResolvePath(config.OutputDirectory);

if (!File.Exists(questionsPath))
{
    throw new FileNotFoundException($"Question set file not found: {questionsPath}");
}

var questions = await LoadQuestionsAsync(questionsPath, config.MaxQuestions);
if (questions.Count == 0)
{
    throw new InvalidOperationException($"No questions found in {questionsPath}");
}

var chatClient = LlmClientFactory.Create(config);
await using var learn = await LearnMcpConnection.CreateAsync(config.LearnMcpEndpoint);

Console.WriteLine($"Provider: {config.ProviderLabel}");
Console.WriteLine($"Model/deployment: {config.ModelName}");
Console.WriteLine($"Learn MCP endpoint: {learn.Endpoint}");
Console.WriteLine($"Learn MCP tools loaded: {learn.Tools.Count}");
Console.WriteLine($"Questions: {questions.Count}");
Console.WriteLine();

var runner = new HarnessRunner(config, chatClient, learn, questions);
var report = await runner.RunAsync();
var artifacts = await HarnessRunner.WriteReportAsync(report, outputDirectory);

Console.WriteLine();
Console.WriteLine("Run complete.");
Console.WriteLine("Scoring: hybrid = 30% heuristic + 70% LLM judge (fallback to heuristic if judge fails)");
Console.WriteLine($"Direct wins: {report.DirectWins}, Scripted wins: {report.ScriptedWins}, Ties: {report.Ties}");
Console.WriteLine($"Direct tokens (in/out/total): {report.DirectInputTokens}/{report.DirectOutputTokens}/{report.DirectTotalTokens}");
Console.WriteLine($"Scripted tokens (in/out/total): {report.ScriptedInputTokens}/{report.ScriptedOutputTokens}/{report.ScriptedTotalTokens}");
Console.WriteLine($"JSON report: {artifacts.JsonPath}");
Console.WriteLine($"Markdown report: {artifacts.MarkdownPath}");

return;

static async Task<IReadOnlyList<HarnessQuestion>> LoadQuestionsAsync(string path, int maxQuestions)
{
    await using var stream = File.OpenRead(path);
    var parsed = await JsonSerializer.DeserializeAsync<List<HarnessQuestion>>(stream, new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    });

    if (parsed is null)
    {
        return [];
    }

    var cleaned = parsed
        .Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Question))
        .Take(maxQuestions)
        .ToList();

    return cleaned;
}

static string ResolvePath(string path)
{
    return Path.IsPathRooted(path)
        ? path
        : Path.GetFullPath(path, Directory.GetCurrentDirectory());
}
