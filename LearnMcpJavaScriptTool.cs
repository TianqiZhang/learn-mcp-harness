using System.ComponentModel;
using System.Text.Json;
using Jint;
using Jint.Native;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

internal sealed class LearnMcpJavaScriptTool
{
    private const int DefaultMaxToolCalls = 8;
    private readonly IReadOnlyDictionary<string, McpClientTool> _tools;

    public LearnMcpJavaScriptTool(IReadOnlyDictionary<string, McpClientTool> tools)
    {
        _tools = tools;
    }

    [Description(
        "Execute JavaScript that orchestrates Microsoft Learn MCP retrieval and returns a compact preprocessing payload for downstream answer generation. " +
        "JavaScript must be synchronous: do not use async/await, Promises, or setTimeout. " +
        "Use helper functions searchDocs(query), fetchDoc(url), and searchCode(query, language). " +
        "These helper functions are synchronous and return results directly. " +
        "Helper response schema: { is_error: boolean, text: string, structured_content: object|null }. " +
        "Common pattern: search multiple queries, fetch high value urls from search results, then narrow down to the most relevant information. " +
        "Return only high-signal extracted evidence (key facts, short snippets, relevant URLs), not a final user-facing answer.")]
    public Task<string> LearnMcpJavascriptAsync(
        [Description("Synchronous JavaScript body (no async/await). Use 'return ...' to return preprocessing output as a string or object.")] string javascript,
        [Description("Max MCP tool calls allowed in this script run (1-40). Optional.")] int max_tool_calls = DefaultMaxToolCalls,
        CancellationToken cancellationToken = default)
    {
        max_tool_calls = Math.Clamp(max_tool_calls, 1, 40);
        Console.WriteLine("[learn_mcp_javascript] script start");
        Console.WriteLine($"[learn_mcp_javascript] max_tool_calls={max_tool_calls}");
        Console.WriteLine(javascript);
        Console.WriteLine("[learn_mcp_javascript] script end");
        var runtime = new JavaScriptRuntime(_tools, max_tool_calls, cancellationToken);
        return Task.FromResult(runtime.Execute(javascript));
    }

    private sealed class JavaScriptRuntime
    {
        private readonly IReadOnlyDictionary<string, McpClientTool> _tools;
        private readonly int _maxToolCalls;
        private readonly CancellationToken _cancellationToken;
        private int _toolCallCount;

        public JavaScriptRuntime(
            IReadOnlyDictionary<string, McpClientTool> tools,
            int maxToolCalls,
            CancellationToken cancellationToken)
        {
            _tools = tools;
            _maxToolCalls = maxToolCalls;
            _cancellationToken = cancellationToken;
        }

        public string Execute(string javascript)
        {
            var engine = new Engine(options => options
                .Strict()
                .LimitRecursion(128)
                .LimitMemory(16_000_000)
                .MaxStatements(50_000)
                .TimeoutInterval(TimeSpan.FromSeconds(20)));

            engine.SetValue("listTools", new Func<object>(ListTools));
            engine.SetValue("callTool", new Func<string, object?, object?>(CallTool));
            engine.SetValue("searchDocs", new Func<string, object?>(query =>
                CallTool("microsoft_docs_search", new Dictionary<string, object?> { ["query"] = query })));
            engine.SetValue("fetchDoc", new Func<string, object?>(url =>
                CallTool("microsoft_docs_fetch", new Dictionary<string, object?> { ["url"] = url })));
            engine.SetValue("searchCode", new Func<string, string?, object?>((query, language) =>
            {
                var args = new Dictionary<string, object?> { ["query"] = query };
                if (!string.IsNullOrWhiteSpace(language))
                {
                    args["language"] = language;
                }

                return CallTool("microsoft_code_sample_search", args);
            }));

            var wrappedScript = "(function(){\n" + javascript + "\n})()";
            var result = engine.Evaluate(wrappedScript);
            return ConvertScriptResultToText(result);
        }

        private object ListTools()
        {
            return _tools.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        private object? CallTool(string toolName, object? args)
        {
            if (!_tools.TryGetValue(toolName, out var tool))
            {
                throw new InvalidOperationException($"Unknown MCP tool: {toolName}");
            }

            _toolCallCount++;
            if (_toolCallCount > _maxToolCalls)
            {
                throw new InvalidOperationException($"Script exceeded max_tool_calls={_maxToolCalls}");
            }

            var callArguments = ConvertArguments(args);
            var result = tool.CallAsync(callArguments, cancellationToken: _cancellationToken)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();

            return new Dictionary<string, object?>
            {
                ["is_error"] = result.IsError,
                ["text"] = ExtractText(result),
                ["structured_content"] = result.StructuredContent
            };
        }

        private static IReadOnlyDictionary<string, object?> ConvertArguments(object? args)
        {
            if (args is null)
            {
                return new Dictionary<string, object?>();
            }

            if (args is IDictionary<string, object> dict)
            {
                return NormalizeDictionary(dict.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value));
            }

            if (args is IDictionary<string, object?> nullableDict)
            {
                return NormalizeDictionary(nullableDict);
            }

            if (args is string json)
            {
                return DeserializeJsonObject(json);
            }

            if (args is JsonElement element)
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("callTool args must be an object.");
                }

                return JsonObjectToDictionary(element);
            }

            // Jint objects typically arrive as dictionaries/POCOs; fallback through JSON to keep conversion deterministic.
            var serialized = JsonSerializer.Serialize(args);
            return DeserializeJsonObject(serialized);
        }

        private static IReadOnlyDictionary<string, object?> DeserializeJsonObject(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("callTool args must be an object.");
            }

            return JsonObjectToDictionary(doc.RootElement);
        }

        private static IReadOnlyDictionary<string, object?> JsonObjectToDictionary(JsonElement element)
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in element.EnumerateObject())
            {
                dict[prop.Name] = ConvertJsonElement(prop.Value);
            }

            return dict;
        }

        private static IReadOnlyDictionary<string, object?> NormalizeDictionary(IDictionary<string, object?> dictionary)
        {
            var normalized = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in dictionary)
            {
                normalized[key] = NormalizeValue(value);
            }

            return normalized;
        }

        private static object NormalizeValue(object? value)
        {
            return value switch
            {
                null => string.Empty,
                JsonElement element => ConvertJsonElement(element),
                JsValue jsValue => NormalizeValue(jsValue.ToObject()),
                _ => value
            };
        }

        private static object ConvertJsonElement(JsonElement value)
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number when value.TryGetInt64(out var i) => i,
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Object => JsonObjectToDictionary(value),
                JsonValueKind.Array => value.EnumerateArray().Select(ConvertJsonElement).ToArray(),
                _ => string.Empty
            };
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

        private static string ConvertScriptResultToText(JsValue result)
        {
            if (result.IsUndefined() || result.IsNull())
            {
                throw new InvalidOperationException("Script did not return a result. Add 'return ...' in the script.");
            }

            if (result.IsString())
            {
                return result.AsString();
            }

            var dotnetValue = result.ToObject();
            if (dotnetValue is string text)
            {
                return text;
            }

            if (dotnetValue is IDictionary<string, object?> dict
                && dict.TryGetValue("final", out var final)
                && final is not null)
            {
                return final.ToString() ?? string.Empty;
            }

            return JsonSerializer.Serialize(dotnetValue, new JsonSerializerOptions { WriteIndented = true });
        }
    }
}
