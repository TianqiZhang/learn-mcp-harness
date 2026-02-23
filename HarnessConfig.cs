internal sealed record HarnessConfig(
    bool UseAzureOpenAi,
    string? AzureOpenAiEndpoint,
    string ModelName,
    string ProviderLabel,
    string LearnMcpEndpoint,
    string QuestionsPath,
    string OutputDirectory,
    int MaxQuestions)
{
    public static HarnessConfig LoadFromEnvironment()
    {
        var azureOpenAiEndpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");
        var useAzureOpenAi = !string.IsNullOrWhiteSpace(azureOpenAiEndpoint);
        var modelName = useAzureOpenAi
            ? Environment.GetEnvironmentVariable("AZURE_OPENAI_DEPLOYMENT_NAME") ?? "gpt-5.1"
            : Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.1";

        return new HarnessConfig(
            UseAzureOpenAi: useAzureOpenAi,
            AzureOpenAiEndpoint: azureOpenAiEndpoint,
            ModelName: modelName,
            ProviderLabel: useAzureOpenAi ? "azure_openai" : "openai",
            LearnMcpEndpoint: Environment.GetEnvironmentVariable("LEARN_MCP_ENDPOINT") ?? "https://learn.microsoft.com/api/mcp",
            QuestionsPath: Environment.GetEnvironmentVariable("HARNESS_QUESTIONS_PATH")
                           ?? Path.Combine(AppContext.BaseDirectory, "questions.json"),
            OutputDirectory: Environment.GetEnvironmentVariable("HARNESS_OUTPUT_DIR") ?? "artifacts",
            MaxQuestions: ParsePositiveIntOrDefault(Environment.GetEnvironmentVariable("HARNESS_MAX_QUESTIONS"), defaultValue: 50));
    }

    private static int ParsePositiveIntOrDefault(string? value, int defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (int.TryParse(value, out var parsed) && parsed > 0)
        {
            return parsed;
        }

        throw new InvalidOperationException("HARNESS_MAX_QUESTIONS must be a positive integer when set.");
    }
}
