using System.Security.Claims;
using OpsAgent.Shared;

namespace OpsAgent.McpServer;

/// <summary>
/// Apps are allowed by app role. People need a scope (what this client may do) and, for
/// actions, also the Mcp.Act role (what this person may do).
/// </summary>
public static class Permissions
{
    public const string ReadScope = "mcp.read";
    public const string ActScope = "mcp.act";

    public static bool CanRead(ClaimsPrincipal user) => IsPerson(user) ? HasScope(user, ReadScope) : user.IsInRole(AppRoles.McpRead);

    public static bool CanAct(ClaimsPrincipal user) => user.IsInRole(AppRoles.McpAct) && (!IsPerson(user) || HasScope(user, ActScope));

    private static bool IsPerson(ClaimsPrincipal user) => user.HasClaim(c => c.Type == "scp");

    private static bool HasScope(ClaimsPrincipal user, string scope) => user.FindAll("scp").Any(c => c.Value.Split(' ').Contains(scope));
}
