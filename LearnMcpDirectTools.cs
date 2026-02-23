using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

internal sealed class LearnMcpDirectTools
{
    private readonly IReadOnlyDictionary<string, McpClientTool> _tools;

    public LearnMcpDirectTools(IReadOnlyDictionary<string, McpClientTool> tools)
    {
        _tools = tools;
    }

    [Description("Search official Microsoft documentation and return relevant chunks.")]
    public Task<string> MicrosoftDocsSearchAsync(
        [Description("Search query, e.g. 'ASP.NET Core minimal api parameter binding'.")] string query,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsTextAsync(
            "microsoft_docs_search",
            new Dictionary<string, object?> { ["query"] = query },
            cancellationToken);
    }

    [Description("Fetch a Microsoft Learn documentation page and return full markdown content.")]
    public Task<string> MicrosoftDocsFetchAsync(
        [Description("A learn.microsoft.com page URL.")] string url,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsTextAsync(
            "microsoft_docs_fetch",
            new Dictionary<string, object?> { ["url"] = url },
            cancellationToken);
    }

    [Description("Search official Microsoft code samples for a task/API and language.")]
    public Task<string> MicrosoftCodeSampleSearchAsync(
        [Description("Search query, e.g. 'Azure Blob upload managed identity'.")] string query,
        [Description("Optional language filter (csharp, python, javascript, etc.).")] string? language = null,
        CancellationToken cancellationToken = default)
    {
        var args = new Dictionary<string, object?> { ["query"] = query };
        if (!string.IsNullOrWhiteSpace(language))
        {
            args["language"] = language;
        }

        return InvokeAsTextAsync("microsoft_code_sample_search", args, cancellationToken);
    }

    private async Task<string> InvokeAsTextAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken cancellationToken)
    {
        if (!_tools.TryGetValue(toolName, out var tool))
        {
            throw new InvalidOperationException($"Required Learn MCP tool not found: {toolName}");
        }

        var result = await tool.CallAsync(args, cancellationToken: cancellationToken);
        var text = ExtractText(result);
        if (result.IsError == true)
        {
            return $"Tool '{toolName}' returned an error:\n{text}";
        }

        return text;
    }

    private static string ExtractText(CallToolResult result)
    {
        var text = result.Content
            .OfType<TextContentBlock>()
            .Select(x => x.Text)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToArray();

        if (text.Length > 0)
        {
            return string.Join("\n\n", text);
        }

        return result.StructuredContent is null
            ? string.Empty
            : JsonSerializer.Serialize(result.StructuredContent, new JsonSerializerOptions { WriteIndented = true });
    }
}
