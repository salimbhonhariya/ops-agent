namespace OpsAgent.AgentApi;

public enum AiProvider { AzureOpenAI, Demo }
public enum McpTransport { Http, Stdio }

public sealed class AgentOptions
{
    public AiOptions Ai { get; set; } = new();
    public McpOptions Mcp { get; set; } = new();
    public AgentLimits Agent { get; set; } = new();
}

public sealed class AiOptions
{
    public AiProvider Provider { get; set; } = AiProvider.AzureOpenAI;
    public string? Endpoint { get; set; }
    public string Deployment { get; set; } = "chat";
    public int MaxOutputTokens { get; set; } = 4000;
}

public sealed class McpOptions
{
    public McpTransport Transport { get; set; } = McpTransport.Http;

    /// <summary>Http: the server's address, including /mcp.</summary>
    public string? Url { get; set; }

    /// <summary>Http: the Entra scope to request, such as api://tenant/name/.default. Empty only in development.</summary>
    public string? Scope { get; set; }

    /// <summary>Stdio: the program to start, and its arguments.</summary>
    public string Command { get; set; } = "dotnet";
    public string[] Arguments { get; set; } = [];

    /// <summary>Stdio: where the local MCP server finds the Web API.</summary>
    public string ApiBaseUrl { get; set; } = "http://localhost:5101";
}

public sealed class AgentLimits
{
    /// <summary>How many times the model may be asked within one run.</summary>
    public int MaxSteps { get; set; } = 8;
    public int MaxToolCallsPerStep { get; set; } = 8;
    public int TimeoutSeconds { get; set; } = 180;
    /// <summary>How often Autopilot looks for new claims.</summary>
    public int AutopilotSeconds { get; set; } = 10;
    public int RunsPerMinute { get; set; } = 20;

    /// <summary>Off: whoever asked for an action can't also approve it.</summary>
    public bool AllowSelfApproval { get; set; } = true;
}
