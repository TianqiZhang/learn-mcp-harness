using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;

internal sealed class LearnMcpConnection : IAsyncDisposable
{
    private readonly McpClient _client;

    private LearnMcpConnection(McpClient client, Uri endpoint, IReadOnlyList<McpClientTool> tools)
    {
        _client = client;
        Endpoint = endpoint;
        Tools = tools;
        ToolMap = tools.ToDictionary(x => x.Name, StringComparer.Ordinal);
    }

    public Uri Endpoint { get; }

    public IReadOnlyList<McpClientTool> Tools { get; }

    public IReadOnlyDictionary<string, McpClientTool> ToolMap { get; }

    public static async Task<LearnMcpConnection> CreateAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var uri = new Uri(endpoint, UriKind.Absolute);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Name = "microsoft-learn",
                Endpoint = uri,
                TransportMode = HttpTransportMode.AutoDetect
            },
            NullLoggerFactory.Instance);

        var client = await McpClient.CreateAsync(
            transport,
            loggerFactory: NullLoggerFactory.Instance,
            cancellationToken: cancellationToken);
        var tools = (await client.ListToolsAsync(cancellationToken: cancellationToken)).ToArray();

        return new LearnMcpConnection(client, uri, tools);
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
