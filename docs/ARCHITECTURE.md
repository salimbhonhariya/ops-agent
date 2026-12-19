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

**Four types.** `POST /api/runs` takes a `level`: `Deterministic`, `Copilot`, `Agent` (the default) or `Conductor`. The first never calls the model. The second calls it once, without any tools, so it can't act whatever it writes. The third lets the model choose tools. The fourth is described below. All share the same tools, citations and storage. See [AgentLevels.cs](../src/AgentApi/AgentLevels.cs).

**Approvals.** Only tools the server marks read-only run by themselves. Everything else, including a tool with no marking, waits for a supervisor. The server stores the proposed call, and a decision refers to it by ID, so the arguments can't change between review and execution. Waiting runs are stored, so they survive restarts and can continue on another replica.

**Acting once.** Each approved action has an idempotency key. The Web API stores the result under that key, so retries, double clicks and crashes don't repeat the action.

**Citations.** Numbers that don't match a real source are removed from the answer. The interface says when an answer cites nothing. This shows where a statement came from. It doesn't prove the model understood the source correctly.

## The Conductor (type 4)

The example is insurance claims. A person sets the objective and the limits. The Conductor does the rest and asks only about exceptions.

```mermaid
flowchart TD
  new([New claim]) --> auto{Autopilot on?}
  auto -->|yes| plan
  auto -->|no: a supervisor starts it| plan
  plan[Conductor plans] --> work
  subgraph work[Specialist agents, at the same time where possible]
    doc[Document Agent]
    cov[Coverage Agent]
    com[Compliance Agent]
    risk[Risk Agent]
  end
  work --> judge{All pass?}
  judge -->|information missing| plan
  judge -->|yes| limits{Web API: within limits?}
  judge -->|concern| person[Supervisor decides]
  limits -->|yes| paid([Paid automatically])
  limits -->|no| person
  person -->|agrees| done([Carried out])
  person -->|takes over| manual([Left to the person])
```

- **Agents.** Each specialist is its own conversation with the model, with its own instructions and only the read-only tools its job needs. Only the Conductor can ask for a payment.
- **Changing the plan.** If a report is incomplete or an agent fails, the Conductor can change the plan and try again, up to three times per task.
- **Limits are code, not instructions.** The agent service requires a pass from all four agents. The Web API then checks, by itself, the amount, the daily total, the policy's validity and cover, and the number of recent claims. It also refuses every automatic decline. The tests include an AI that approves everything, and it can't get past these checks.
- **Concerns stay.** The Conductor can ask the Document Agent again when information is missing. It can't clear a concern from the other three by asking again.
- **Autopilot** looks for new claims every 10 seconds. It's off at first, and only supervisors can change it. One claim is never handled by two runs at once.
- **If a server stops,** an unfinished run continues when Autopilot or **Process new claims now** next looks, about 11 minutes after its last progress. Payments have an idempotency key, so nothing is paid twice.

| Web API setting | Default | Meaning |
|---|---|---|
| `Claims__AutoLimitPerClaim` | 1000 | Highest automatic payment for one claim |
| `Claims__AutoLimitPerDay` | 5000 | Highest total per day (UTC) |
| `Claims__AutoMaxRecentClaims` | 1 | Earlier claims allowed on the policy in 12 months |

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
- The Conductor pays small, clear claims without asking anyone. That is the point of type 4, so check the limits before you turn it on.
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
| `GET /api/claims`, `/{id}`, `/{id}/attachments/{name}`, `GET /api/policies/{number}`, `/{number}/claims` | Claims and policies | `Knowledge.Read` |
| `POST /api/claims`, `POST /api/claims/{id}/settlement` | Submit and settle claims | `Knowledge.Act` |
| `GET /api/audit` | Recent actions | `Knowledge.Act` |

All services have `/healthz` (running) and `/readyz` (storage reachable). Actions need an `Idempotency-Key` header.

## Files

```text
src/Shared      Contracts.cs  JsonStore.cs (state with optimistic locking)  Platform.cs (sign-in, storage, health)
src/Api         Program.cs (endpoints)  Actions.cs (idempotency, audit)  Library.cs (search)  Claims.cs (claims, payment limits)  Data/ (sample documents)
src/McpServer   Program.cs (transport switch)  Tools.cs  Permissions.cs  KnowledgeApi.cs
src/AgentApi    Program.cs (endpoints, SSE)  AgentService.cs (loop, approvals)  AgentLevels.cs (types 1 and 2)  Conductor.cs  ClaimCase.cs  Autopilot.cs (type 4)  McpToolSource.cs  Models.cs  Run.cs  Users.cs
src/Web/src     App.tsx  components/ (Compare, Chat, ConductorPage, CaseView, RunView, ApprovalDrawer)  state.ts  api.ts  sse.ts
tests           ApiTests  McpTests (stdio and HTTP)  AgentTests  LevelTests  ConductorTests  Fixtures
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
