using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpsAgent.Shared;

namespace OpsAgent.AgentApi;

/// <summary>
/// Connects to the MCP server over HTTPS or stdio. The tool list is read again for every
/// run, so tools added to the server appear without changing or restarting the agent.
/// </summary>
public sealed class McpToolSource(AgentOptions options, IServiceProvider services, ILoggerFactory logs, IHttpMessageHandlerFactory handlers) : IAsyncDisposable
{
    public const string HttpClientName = "mcp";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private McpClient? _client;

    public async Task<IReadOnlyList<McpClientTool>> GetToolsAsync(CancellationToken ct)
    {
        var client = await ConnectAsync(null, ct);
        try { return [.. await client.ListToolsAsync(cancellationToken: ct)]; }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The server may have restarted since the last run. Connect again, once.
            logs.CreateLogger<McpToolSource>().LogWarning(ex, "Reconnecting to the MCP server");
            client = await ConnectAsync(client, ct);
            return [.. await client.ListToolsAsync(cancellationToken: ct)];
        }
    }

    /// <summary>
    /// Only tools the server clearly marks read-only run without approval. A tool with no
    /// marking counts as an action, so a mistake there asks too often instead of not at all.
    /// </summary>
    public static bool NeedsApproval(McpClientTool tool) => tool.ProtocolTool.Annotations?.ReadOnlyHint != true;

    public static async Task<CallToolResult> CallAsync(McpClientTool tool, JsonElement arguments, JsonObject? meta, CancellationToken ct)
    {
        var values = arguments.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        return await (meta is null ? tool : tool.WithMeta(meta)).CallAsync(values, cancellationToken: ct);
    }

    private async Task<McpClient> ConnectAsync(McpClient? broken, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is not null && _client != broken) return _client;
            if (_client is not null) { await _client.DisposeAsync(); _client = null; }
            return _client = await McpClient.CreateAsync(CreateTransport(), new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "ops-agent", Version = "1.0.0" },
            }, logs, ct);
        }
        finally { _gate.Release(); }
    }

    private IClientTransport CreateTransport()
    {
        var mcp = options.Mcp;
        if (mcp.Transport == McpTransport.Stdio)
            return new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "ops-knowledge",
                Command = mcp.Command,
                Arguments = mcp.Arguments,
                // Start from a minimal environment, so this process's settings and credentials aren't passed on.
                InheritEnvironmentVariables = false,
                EnvironmentVariables = new Dictionary<string, string?>(StdioClientTransportOptions.GetDefaultEnvironmentVariables())
                {
                    ["Api__BaseUrl"] = mcp.ApiBaseUrl,
                    ["Mcp__EnableActions"] = "true", // the agent has its own approval step
                },
            }, logs);

        HttpMessageHandler handler = handlers.CreateHandler(HttpClientName);
        if (mcp.Scope is { Length: > 0 } scope)
            handler = new BearerTokenHandler(services.GetRequiredService<TokenCredential>(), scope) { InnerHandler = handler };
        return new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = "ops-knowledge",
            Endpoint = new Uri(mcp.Url!),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, new HttpClient(handler, disposeHandler: false), logs, ownsHttpClient: true);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync();
        _gate.Dispose();
    }
}
