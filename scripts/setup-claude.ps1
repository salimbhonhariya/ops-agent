# Builds the local MCP server and prints ready-to-use settings for Claude Desktop and
# Claude Code, with the right paths for this computer. It doesn't change your Claude settings.
param(
    [string]$ApiUrl = 'http://localhost:5101',
    [switch]$EnableActions   # also offer create_ticket and set_document_status
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root 'artifacts/mcp'

dotnet publish (Join-Path $root 'src/McpServer') --configuration Release --output $out --nologo --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'The build failed. If a file is in use, close Claude and try again.' }

$dll = (Join-Path $out 'OpsAgent.McpServer.dll').Replace('\', '/')
$actions = $EnableActions.ToString().ToLower()
$config = [ordered]@{ mcpServers = [ordered]@{ 'ops-knowledge' = [ordered]@{
    command = 'dotnet'; args = @($dll, '--stdio'); env = [ordered]@{ Api__BaseUrl = $ApiUrl; Mcp__EnableActions = $actions } } } }

Write-Host "`nBuilt: $dll" -ForegroundColor Green
Write-Host "`n--- Claude Desktop: Settings > Developer > Edit Config, then restart Claude Desktop ---" -ForegroundColor Cyan
Write-Host 'If the file already has an mcpServers block, add only the "ops-knowledge" part to it.'
$config | ConvertTo-Json -Depth 6
Write-Host "`n--- Claude Code, for all your projects ---" -ForegroundColor Cyan
"claude mcp add --env Api__BaseUrl=$ApiUrl --env Mcp__EnableActions=$actions --transport stdio --scope user ops-knowledge -- dotnet `"$dll`" --stdio"
Write-Host "`nInside this repository you don't need that command: Claude Code reads .mcp.json and asks you to approve it.`n"
