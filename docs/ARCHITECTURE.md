# Architecture

```mermaid
flowchart LR
  person([Person]) -->|Entra sign-in| agent
  supervisor([Supervisor]) -->|approves| agent
  subgraph aca[Azure Container Apps]
    agent[Agent + web UI<br/>public, sign-in required]
    mcp[MCP server<br/>public, token required]
    api[Web API<br/>internal only]
  end
  agent -->|MCP over HTTPS<br/>app roles Mcp.Read, Mcp.Act| mcp
  mcp -->|HTTPS<br/>app roles Knowledge.Read, Knowledge.Act| api
  agent --> model[Azure OpenAI<br/>in Microsoft Foundry]
  agent --> runs[(Blob: runs)]
  api --> records[(Blob: tickets, audit)]
  claudeRemote[Claude Code] -->|token from az login| mcp
  subgraph pc[Your computer]
    claude[Claude Desktop / Claude Code] <-->|stdio| local[MCP server process]
    local -->|HTTP| localApi[Local Web API]
  end
```

Every arrow inside Azure uses a managed identity. There are no keys, passwords or connection strings. Key Vault exists but is empty, ready for a secret if you ever need one.

## Local stdio compared with Azure HTTPS

It's one program. `--stdio` (or `MCP_TRANSPORT=stdio`) picks the transport, and the tools are the same.

```mermaid
sequenceDiagram
  participant C as Claude (your computer)
  participant S as MCP server (stdio)
  participant L as Local Web API
  C->>S: starts "dotnet OpsAgent.McpServer.dll --stdio"
  C->>S: tools/list (works without the API)
  C->>C: asks you before running a tool
  C->>S: tools/call search_documents
  S->>L: GET /api/documents/search
  L-->>C: passages
```

```mermaid
sequenceDiagram
  participant U as Person
  participant A as Agent
  participant M as MCP server (HTTPS)
  participant W as Web API (internal)
  participant V as Supervisor
  U->>A: "Open a ticket for a new laptop"
  A->>M: tools/list + Entra token
  M-->>A: only the tools this token allows
  A->>M: search_documents (read-only: runs at once)
  M->>W: with the MCP server's own token
  A-->>U: create_ticket needs approval. The run is saved and stops.
  V->>A: sees the exact arguments, approves
  A->>M: create_ticket + who asked, who approved, idempotency key
  M->>W: same details
  W->>W: creates it once, writes the audit log
  A-->>U: answer with citations
```

## How it works

**Finding tools.** The agent reads the tool list from the MCP server for every run. Add a tool to the server and the agent can use it without a code change. Any tool whose result has a `sources` list gets numbered citations.

**Approvals.** Only tools the server marks read-only run by themselves. Everything else, including a tool with no marking, waits for a supervisor. The server stores the proposed call, and a decision refers to it by ID, so the arguments can't change between review and execution. Waiting runs are stored, so they survive restarts and can continue on another replica.

**Acting once.** Each approved action has an idempotency key. The Web API stores the result under that key, so retries, double clicks and crashes don't repeat the action.

**Citations.** Numbers that don't match a real source are removed from the answer. The interface says when an answer cites nothing. This shows where a statement came from. It doesn't prove the model understood the source correctly.

## Security

| Topic | What protects it |
|---|---|
| People using the agent | Entra sign-in. Approving needs the `Agent.Supervisor` role. People see only their own runs, and supervisors see all. |
| MCP server | Checks the token's signature, issuer, audience, expiry and permissions. Tools a caller can't use aren't listed. |
| People calling it directly | Reading needs the `mcp.read` scope. Actions need the `mcp.act` scope **and** the `Mcp.Act` role. |
| Web API | Not reachable from the internet. Accepts only the MCP server's identity. |
| Tokens | Never passed on. Each service gets its own token for the next one. |
| Storage | Separate containers. The agent can't change the audit log. |
| Azure permissions | One identity per app, listed in [rbac.bicep](../infra/modules/rbac.bicep). |
| Prompt injection | Documents are treated as data in the prompt, but a prompt can't guarantee that. The approval step and tool permissions are the real limits. |
| Development shortcuts | The services refuse to start with them outside the Development environment. |

**Good to know**
- The agent tells the MCP server who asked and who approved. The MCP server trusts that because only the agent's identity has the app role. Give `Mcp.Act` to no other app.
- With `stdio`, the approval is Claude's own permission prompt. Action tools are off unless you turn them on. If you let Claude run a tool without asking, nothing else will ask.
- Supervisors can approve their own requests by default, so one person can try the system. Turn that off for real use: `ALLOW_SELF_APPROVAL=false`.
- The sample knowledge base uses keyword search over five built-in documents. Replace [Library.cs](../src/Api/Library.cs) for real content.
- Runs, tickets and audit entries are kept until you delete them. Decide how long you need them.

## Web API

| Endpoint | Purpose | Role |
|---|---|---|
| `GET /api/documents/search?q=` | Search | `Knowledge.Read` |
| `GET /api/documents/{id}`, `/{id}/metadata` | Read, inspect | `Knowledge.Read` |
| `GET /api/tickets/{id}` | Look up a ticket | `Knowledge.Read` |
| `POST /api/tickets` | Create a ticket | `Knowledge.Act` |
| `PUT /api/documents/{id}/status` | Publish, flag or archive | `Knowledge.Act` |
| `GET /api/audit` | Recent actions | `Knowledge.Act` |

All services have `/healthz` (running) and `/readyz` (storage reachable). Actions need an `Idempotency-Key` header.

## Files

```text
src/Shared      Contracts.cs  JsonStore.cs (state with optimistic locking)  Platform.cs (sign-in, storage, health)
src/Api         Program.cs (endpoints)  Actions.cs (idempotency, audit)  Library.cs (search)  Data/ (sample documents)
src/McpServer   Program.cs (transport switch)  Tools.cs  Permissions.cs  KnowledgeApi.cs
src/AgentApi    Program.cs (endpoints, SSE)  AgentService.cs (loop, approvals)  McpToolSource.cs  Models.cs  Run.cs  Users.cs
src/Web/src     App.tsx  components/ (RunView, ApprovalDrawer)  state.ts  api.ts  sse.ts
tests           ApiTests  McpTests (stdio and HTTP)  AgentTests  Fixtures
infra           main.bicep  resources.bicep  modules/ (app, app-registrations, rbac, data, ai, host, monitoring)
scripts         setup-claude.ps1  mcp-auth-header.ps1  smoke-test.ps1
```

## Verify against current docs

Checked in December 2026. These are the parts most likely to change:

| Detail | Used here | Check |
|---|---|---|
| .NET version | 10 LTS. Support for 8 and 9 ended on 10 November 2026. | [Support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) |
| MCP C# SDK | 2.5.0. Stateless HTTP is its default, and the 2026-07-28 protocol has no sessions. | [SDK docs](https://csharp.sdk.modelcontextprotocol.io/) |
| Interactive MCP sign-in | Entra needs the app's ID URI to equal the server URL, which takes a domain verified in your tenant. Without one, Claude Code uses a token from `az login` instead. | [Secure an MCP server](https://learn.microsoft.com/entra/agent-id/secure-mcp-server-with-entra-id) |
| Model and API | `gpt-5.4-mini` on the Responses API. Newer models don't support tools with reasoning on Chat Completions. | [Reasoning models](https://learn.microsoft.com/azure/foundry/openai/how-to/reasoning) |
| OpenAI .NET library | 2.15.0. The Responses client and token sign-in are marked experimental (`OPENAI001`). | [Release notes](https://github.com/openai/openai-dotnet/releases) |
| Sign-in without a secret | `override-use-mi-fic-assertion-client-id` in built-in authentication | [Container Apps authentication](https://learn.microsoft.com/azure/container-apps/authentication) |
| App registrations in Bicep | Microsoft Graph extension 1.0.0 | [Graph Bicep](https://learn.microsoft.com/graph/templates/bicep/) |
| Claude settings | `.mcp.json`, `claude mcp add`, `headersHelper` | [Claude Code MCP](https://code.claude.com/docs/en/mcp) |
