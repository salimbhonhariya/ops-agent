# Setup checklist

Commands are for PowerShell 7, from the repository root.

## 1. Run the local demo

- [ ] `docker compose up --build`
- [ ] Open http://localhost:5100 and select **Run all** to compare the four types.
- [ ] In the third column, select **Review** and approve the request. The answer names the ticket and cites its sources.
- [ ] On the **Conductor** page, turn Autopilot on. It settles the small, clear claims and asks you about the others.
- [ ] Stop with `Ctrl+C`. `docker compose down -v` also deletes the demo's data.

The demo's answers come from simple rules, not an AI model.

## 2. Connect Claude on your computer

- [ ] Keep the Web API running: `docker compose up`, or `dotnet run --project src/Api`.
- [ ] Build the server and print your settings: `./scripts/setup-claude.ps1`

Claude starts the built program, not `dotnet run`, because build messages would break the `stdio` connection. Run the script again after changing the server. Close Claude first, since it keeps the file open.

**Claude Code, in this repository:** [.mcp.json](../.mcp.json) is ready. Start `claude` here, approve `ops-knowledge`, and check it with `/mcp`.

**Claude Code, in every project:** use the command the script prints:

```powershell
claude mcp add --env Api__BaseUrl=http://localhost:5101 --env Mcp__EnableActions=false --transport stdio --scope user ops-knowledge -- dotnet "C:/path/to/repo/artifacts/mcp/OpsAgent.McpServer.dll" --stdio
```

Use one of the two, not both.

**Claude Desktop:** go to **Settings > Developer > Edit Config**, which opens `%APPDATA%\Claude\claude_desktop_config.json` (macOS: `~/Library/Application Support/Claude/`). Add this with your own path, then restart Claude Desktop:

```json
{
  "mcpServers": {
    "ops-knowledge": {
      "command": "dotnet",
      "args": ["C:/path/to/repo/artifacts/mcp/OpsAgent.McpServer.dll", "--stdio"],
      "env": { "Api__BaseUrl": "http://localhost:5101", "Mcp__EnableActions": "false" }
    }
  }
}
```

- [ ] Ask Claude: *"Use ops-knowledge to find out why my VPN disconnects."*

| Setting | Meaning |
|---|---|
| `Api__BaseUrl` | Where the Web API is |
| `Mcp__EnableActions` | `true` adds `create_ticket` and `set_document_status`. Claude's permission prompt is then the approval. |

If the server doesn't connect, run `dotnet artifacts/mcp/OpsAgent.McpServer.dll --stdio` yourself. It should wait silently. Errors appear in the terminal.

## 3. Deploy to Azure

**Cost:** three small containers run all the time, even when nobody uses them. The model, storage, registry and logs are charged too. `azd env set MIN_REPLICAS 0` lets the containers stop when idle, which makes the first request slow. Estimate with the [pricing calculator](https://azure.microsoft.com/pricing/calculator/).

**You need:**
- [Azure Developer CLI](https://learn.microsoft.com/azure/developer/azure-developer-cli/install-azd): `winget install Microsoft.Azd`
- Owner on the subscription, or Contributor plus Role Based Access Control Administrator
- In Microsoft Entra ID: permission to create app registrations and grant app roles, such as Cloud Application Administrator

Then:

- [ ] Sign in and choose a name and region. Check that the region has quota for the model in `infra/main.bicep`.
  ```powershell
  azd auth login
  azd env new opsagent-prod
  azd env set AZURE_LOCATION eastus2
  ```
- [ ] Preview, then create and deploy:
  ```powershell
  azd provision --preview
  azd up
  azd provision   # once more, so health checks are added for the real apps
  ```
- [ ] Open the address from `azd env get-value AGENT_URL` and sign in. You're the first supervisor. New permissions can take several minutes to work.

**Autopilot and cost:** Autopilot is off after deployment. The Conductor makes 15 to 25 model calls for each claim, so try single claims first and watch the cost. Autopilot also needs a running container, so it stops working while the agent is idle with `MIN_REPLICAS=0`.

**More supervisors:** Entra admin centre > **Enterprise applications** > *Ops Agent* > **Users and groups** > add the **Supervisor** role. They sign out and in again.

**Before real use:** `azd env set ALLOW_SELF_APPROVAL false`, then `azd provision`.

## 4. Connect Claude Code to Azure

This uses a short-lived token from `az login`. Nothing is saved.

```powershell
$url = azd env get-value MCP_URL
$scope = azd env get-value MCP_SCOPE
$script = (Resolve-Path ./scripts/mcp-auth-header.ps1).Path.Replace('\', '/')
$json = @{ type = 'http'; url = $url; headersHelper = "pwsh -NoProfile -File `"$script`" -Scope $scope" } | ConvertTo-Json -Compress
claude mcp add-json ops-knowledge-azure $json --scope user
```

You get the read-only tools. To use actions, a person also needs the **Use action tools** (`Mcp.Act`) role on the *Ops Agent - MCP server* enterprise application.

Claude Desktop connects to remote servers with an interactive sign-in, which needs a domain verified in your tenant. See "Verify against current docs" in [ARCHITECTURE.md](ARCHITECTURE.md).

## 5. Push to GitHub

```powershell
git init -b main
git add -A
git status          # check that no .env file or claude_desktop_config.json is listed
git commit -m "Initial commit"
gh repo create ops-agent --private --source . --remote origin
git push -u origin main
```

If the push is refused because of the `workflow` scope, run `gh auth refresh -s workflow` and push again. The tests run on every push. Deployment is skipped until step 6.

## 6. Deploy automatically from GitHub

GitHub signs in with OpenID Connect, so no secret is stored. Do this after the first `azd up`.

- [ ] Create an identity for GitHub in its own resource group:
  ```powershell
  $repo = gh repo view --json nameWithOwner --jq .nameWithOwner
  $owner, $name = $repo.Split('/')
  $ownerId = gh api "repos/$repo" --jq .owner.id
  $repoId = gh api "repos/$repo" --jq .id
  $sub = az account show --query id -o tsv

  az group create --name rg-opsagent-github --location eastus2
  az identity create -g rg-opsagent-github --name id-opsagent-github
  $clientId = az identity show -g rg-opsagent-github -n id-opsagent-github --query clientId -o tsv
  $principalId = az identity show -g rg-opsagent-github -n id-opsagent-github --query principalId -o tsv

  az identity federated-credential create -g rg-opsagent-github --identity-name id-opsagent-github --name main `
    --issuer https://token.actions.githubusercontent.com --audiences api://AzureADTokenExchange `
    --subject "repo:$owner@$ownerId/$name@${repoId}:ref:refs/heads/main"
  ```
  Repositories created before 15 July 2026 use `repo:OWNER/NAME:ref:refs/heads/main` instead. If sign-in fails with `AADSTS700213`, the error shows the exact subject to use.
- [ ] Allow it to deploy. The condition limits it to handing out the four roles this system uses:
  ```powershell
  $roles = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe, 4633458b-17de-408a-b874-0445c86b69e6, 5e0bd9bd-7b93-4f28-af87-19fc36ad61bd, 7f951dda-4ed3-4680-a7ca-43fe172d538d'
  $condition = "((!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})) OR (@Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {$roles})) AND ((!(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'})) OR (@Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {$roles}))"
  $who = '--assignee-object-id', $principalId, '--assignee-principal-type', 'ServicePrincipal', '--scope', "/subscriptions/$sub"
  az role assignment create @who --role Contributor
  az role assignment create @who --role 'Role Based Access Control Administrator' --condition-version 2.0 --condition $condition
  ```
  Contributor covers the whole subscription, so anyone who can push to `main` can change everything in it. Use a separate subscription if you can.
- [ ] Save the settings as repository variables. They're IDs, not secrets:
  ```powershell
  gh variable set AZURE_CLIENT_ID --body $clientId
  gh variable set AZURE_TENANT_ID --body (az account show --query tenantId -o tsv)
  gh variable set AZURE_SUBSCRIPTION_ID --body $sub
  foreach ($v in 'AZURE_ENV_NAME', 'AZURE_LOCATION', 'API_CLIENT_ID', 'MCP_CLIENT_ID', 'AGENT_CLIENT_ID') { gh variable set $v --body (azd env get-value $v) }
  ```
  If you changed `ALLOW_SELF_APPROVAL` or `MIN_REPLICAS`, set those here too. Otherwise the next deployment puts back the defaults.
- [ ] Protect `main`: require a pull request and the CI checks.
- [ ] Push a change to `main` and watch the **Actions** tab.

## 7. Smoke test

`./scripts/setup-claude.ps1` and `docker compose up` first, then:

- [ ] **Local API, local stdio MCP, HTTP MCP and an agent run with approval:** `./scripts/smoke-test.ps1` ends with `All checks passed.`
- [ ] **Claude:** `/mcp` shows `ops-knowledge` as connected, and Claude can answer the VPN question.
- [ ] **Azure MCP:** a call without a token gets 401, then `tools/list` and `tools/call` work:
  ```powershell
  ./scripts/smoke-test.ps1 -McpUrl (azd env get-value MCP_URL) -Scope (azd env get-value MCP_SCOPE)
  ```
- [ ] **Azure agent, in the browser:** ask the laptop question. The run stops for approval. Approve it, and check that the ticket number and citations appear.
- [ ] **Someone without the supervisor role** sees no Approvals button and can't see your runs.

## 8. Remove everything

```powershell
azd down --purge
az group delete --name rg-opsagent-github
```

`--purge` releases the names of the AI resource and Key Vault, which stay reserved otherwise. Then delete the three *Ops Agent* entries under **App registrations** in the Entra admin centre.
