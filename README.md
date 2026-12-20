# Ops Agent

An AI agent that finds its tools through the Model Context Protocol (MCP). It looks things up in a knowledge base, answers with citations, and asks a supervisor before it changes anything. The same MCP server works in Claude Desktop and Claude Code on your computer.

| Folder | Contents |
|---|---|
| [src/Api](src/Api) | Web API: documents, tickets, insurance claims, audit log |
| [src/McpServer](src/McpServer) | MCP server: `stdio` for local Claude, Streamable HTTP for Azure |
| [src/AgentApi](src/AgentApi) | Agents: all four types, approvals, Autopilot, streaming |
| [src/Web](src/Web) | React interface: comparison page, chat, tool trace, approval drawer |
| [src/Shared](src/Shared) | Sign-in, storage and data shapes used by all three services |
| [tests](tests), [infra](infra), [.github/workflows](.github/workflows) | Tests, Bicep templates, CI and deployment |

## Try it locally

You need only Docker. There's no Azure account, cost or API key: a storage emulator and a rule-based stand-in replace Azure and the AI model.

```powershell
docker compose up --build
```

- Agent: http://localhost:5100
- Web API: http://localhost:5101/swagger
- MCP server: http://localhost:5102/mcp (for MCP clients, not browsers)

The **Compare types** page runs one question through four kinds of AI, side by side. **Agent chat** is a conversation with the third kind, and **Conductor** is where you govern the fourth.

| Type | Picks the steps | Writes the answer | Makes changes | People |
|---|---|---|---|---|
| 1. Deterministic AI | Fixed rules | A template | No | Configure the rules |
| 2. Assistive Copilot | One fixed search | AI model | No, it writes drafts for you | Direct every step |
| 3. Dynamic Agentic AI | AI model | AI model | Yes, each one approved | Supervise |
| 4. Conductor AI | AI model, directing four specialist agents | AI model | Yes, within fixed limits | Handle exceptions |

In the local demo, simple rules stand in for the AI model. You see how each type works, but not real AI answers.

## Use it in Claude

You need the [.NET SDK](https://dotnet.microsoft.com/download), version 10 or later. Keep the Web API running.

```powershell
./scripts/setup-claude.ps1                  # read-only tools
./scripts/setup-claude.ps1 -EnableActions   # also tools that make changes
```

This builds the server and prints the settings for Claude Desktop and Claude Code with the paths on your computer. Details: [docs/SETUP.md](docs/SETUP.md#2-connect-claude-on-your-computer).

## Test

```powershell
dotnet test --solution OpsAgent.slnx
./scripts/smoke-test.ps1                    # needs docker compose and setup-claude.ps1 first
```

## Deploy to Azure

See [docs/SETUP.md](docs/SETUP.md#3-deploy-to-azure). The design and security model are in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
-----------------------------
Level 1: Deterministic AI

"The developer defines the process. AI follows it."

Fixed workflows and predefined rules.
Predictable tool invocation.
Limited independent decision-making.
May use LLMs or RAG for document understanding.

Example: Extract invoice details, validate predefined fields, and return structured results.

Level 2: Assistive Copilot

"The human drives. AI assists."

Conversational assistance.
Document understanding and contextual reasoning.
Suggestions, recommendations, and content generation.
Human controls major decisions and actions.

Example: A user asks AI to compare contracts, identify differences, and recommend improvements.

Level 3: Dynamic Agentic AI

"The human defines the goal. AI plans and executes. Human supervises."

Dynamic planning and task decomposition.
Autonomous tool selection.
Multi-step execution.
Result evaluation and replanning.
Human approval at defined checkpoints.

Example: AI receives a contract review objective, identifies required analyses, invokes relevant tools, evaluates findings, and generates a report.

Level 4: Conductor / Self-Directed AI

"The human defines objectives and boundaries. AI coordinates specialized agents."

A conductor orchestrates multiple specialized agents.
Agents receive delegated tasks and responsibilities.
Dynamic coordination and task dependencies.
Shared context and execution monitoring.
Human governance and exception handling.

Example: A conductor coordinates Legal, Financial, Compliance, and Reporting agents to complete a comprehensive contract assessment.
<img width="910" height="413" alt="TypesofAgents" src="https://github.com/user-attachments/assets/210cb5e8-335f-4e62-93dc-851ef482aa75" />
