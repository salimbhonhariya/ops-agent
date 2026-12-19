# Checks the system from end to end.
#   Local:  ./scripts/smoke-test.ps1
#   Azure:  ./scripts/smoke-test.ps1 -McpUrl https://.../mcp -Scope api://.../.default
# In Azure it checks the MCP server. The agent needs a browser sign-in: see docs/SETUP.md.
param(
    [string]$McpUrl = 'http://localhost:5102/mcp',
    [string]$Scope,
    [string]$ApiUrl = 'http://localhost:5101',
    [string]$AgentUrl = 'http://localhost:5100'
)
$ErrorActionPreference = 'Stop'
$readOnly = 'get_claim', 'get_claim_attachment', 'get_document', 'get_document_metadata', 'get_policy', 'get_policy_history', 'get_ticket', 'list_claims', 'search_documents'

function Assert-That([bool]$Condition, [string]$What) {
    if (-not $Condition) { throw "FAILED: $What" }
    Write-Host "  ok  $What" -ForegroundColor Green
}

function Invoke-Mcp([string]$Method, $Params = @{}, [hashtable]$Headers = @{}) {
    $body = @{ jsonrpc = '2.0'; id = 1; method = $Method; params = $Params } | ConvertTo-Json -Depth 10
    $all = $Headers + @{ Accept = 'application/json, text/event-stream'; 'MCP-Protocol-Version' = '2025-11-25' }
    $response = Invoke-WebRequest $McpUrl -Method Post -Body $body -ContentType 'application/json' -Headers $all -SkipHttpErrorCheck
    $text = if ($response.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($response.Content) } else { $response.Content }
    $data = ($text -split "`n" | Where-Object { $_ -like 'data:*' } | Select-Object -Last 1) -replace '^data:\s*'
    [pscustomobject]@{ Status = [int]$response.StatusCode; Headers = $response.Headers; Message = if ($data) { $data | ConvertFrom-Json -Depth 30 } }
}

function Read-Events([string]$Text) {
    foreach ($block in $Text -split "\r?\n\r?\n") {
        if ($block -match '(?m)^event: (.+?)\r?$') { $type = $Matches[1]; if ($block -match '(?m)^data: (.+?)\r?$') { [pscustomobject]@{ Type = $type; Data = $Matches[1] | ConvertFrom-Json -Depth 30 } } }
    }
}

$auth = @{}
if ($Scope) {
    Write-Host '1. Remote MCP sign-in'
    $anonymous = Invoke-Mcp 'tools/list'
    Assert-That ($anonymous.Status -eq 401) 'a call without a token is refused'
    Assert-That ("$($anonymous.Headers['WWW-Authenticate'])" -match 'resource_metadata=') 'the answer says where to sign in'
    $auth.Authorization = ((& "$PSScriptRoot/mcp-auth-header.ps1" -Scope $Scope) | ConvertFrom-Json).Authorization
    Assert-That ($auth.Authorization -like 'Bearer *') 'got a token with az login'
}
else {
    Write-Host '1. Local Web API'
    Assert-That ((Invoke-RestMethod "$ApiUrl/readyz").status -eq 'ready') 'the API is ready'
    $found = Invoke-RestMethod "$ApiUrl/api/documents/search?q=password%20length"
    Assert-That ($found.sources[0].documentId -eq 'password-policy') 'search finds the password policy'

    Write-Host '2. Local MCP server over stdio, as Claude starts it'
    $dll = Join-Path (Split-Path $PSScriptRoot) 'artifacts/mcp/OpsAgent.McpServer.dll'
    if (-not (Test-Path $dll)) { throw 'Run ./scripts/setup-claude.ps1 first.' }
    $start = [Diagnostics.ProcessStartInfo]@{ FileName = 'dotnet'; RedirectStandardInput = $true; RedirectStandardOutput = $true; RedirectStandardError = $true }
    $start.ArgumentList.Add($dll); $start.ArgumentList.Add('--stdio'); $start.Environment['Api__BaseUrl'] = $ApiUrl
    $server = [Diagnostics.Process]::Start($start)
    try {
        $send = { param($m) $server.StandardInput.WriteLine(($m | ConvertTo-Json -Depth 10 -Compress)); $server.StandardInput.Flush() }
        $receive = { $line = $server.StandardOutput.ReadLineAsync(); if (-not $line.Wait(20000) -or -not $line.Result) { throw 'The stdio server did not answer.' }; $line.Result | ConvertFrom-Json -Depth 30 }
        & $send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2025-11-25'; capabilities = @{}; clientInfo = @{ name = 'smoke-test'; version = '1' } } }
        Assert-That ((& $receive).result.serverInfo.name -eq 'ops-knowledge') 'the server introduces itself'
        & $send @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
        & $send @{ jsonrpc = '2.0'; id = 2; method = 'tools/list' }
        Assert-That (-not (Compare-Object ((& $receive).result.tools.name) $readOnly)) 'it offers only the read-only tools'
        & $send @{ jsonrpc = '2.0'; id = 3; method = 'tools/call'; params = @{ name = 'search_documents'; arguments = @{ query = 'vpn disconnects' } } }
        Assert-That ((& $receive).result.structuredContent.sources[0].section -eq 'Connection problems') 'tools/call returns the right passage'
    }
    finally { if (-not $server.HasExited) { $server.Kill() } }
}

Write-Host '3. MCP server over HTTP'
$tools = (Invoke-Mcp 'tools/list' @{} $auth).Message.result.tools.name
Assert-That (-not ($readOnly | Where-Object { $_ -notin $tools })) "tools/list returns: $($tools -join ', ')"
$call = Invoke-Mcp 'tools/call' @{ name = 'get_document_metadata'; arguments = @{ documentId = 'vpn-access' } } $auth
Assert-That ($call.Message.result.structuredContent.owner -eq 'Network Team') 'tools/call reaches the Web API'

if (-not $Scope) {
    $refused = Invoke-Mcp 'tools/call' @{ name = 'create_ticket'; arguments = @{ title = 'x'; description = 'x' } }
    Assert-That ($refused.Message.result.isError -and "$($refused.Message.result.content.text)" -match 'approval') 'an action without an approval is refused'

    Write-Host '4. Agent run with approval'
    $headers = @{ 'X-OpsAgent-Request' = '1' }
    $post = { param($path, $body) (Invoke-WebRequest "$AgentUrl$path" -Method Post -Headers $headers -ContentType 'application/json' -Body ($body | ConvertTo-Json)).Content }
    $text = & $post '/api/runs' @{ question = 'My laptop is broken. How do I get a new one? Please open a ticket.' }
    if ($text -is [byte[]]) { $text = [Text.Encoding]::UTF8.GetString($text) }
    $run = (Read-Events $text | Where-Object Type -eq 'done').Data
    $step = $run.steps | Where-Object status -eq 'AwaitingApproval'
    Assert-That ($step.tool -eq 'create_ticket') 'the agent searched first, then stopped for approval'
    $text = & $post "/api/runs/$($run.id)/decisions" @{ callId = $step.callId; approve = $true }
    if ($text -is [byte[]]) { $text = [Text.Encoding]::UTF8.GetString($text) }
    $run = (Read-Events $text | Where-Object Type -eq 'done').Data
    Assert-That ($run.status -eq 'Completed' -and $run.answer -match 'TKT-') "answered: $($run.answer)"
    Assert-That ($run.grounded -and $run.citations.Count -gt 0) 'the answer cites its sources'
    $audit = (Invoke-RestMethod "$ApiUrl/api/audit?top=1")[0]
    Assert-That ($audit.approvalId -like "$($run.id)*") 'the audit log names the approval'

    Write-Host '5. The first two types never act'
    foreach ($level in 'Deterministic', 'Copilot') {
        $text = & $post '/api/runs' @{ question = 'My laptop is broken. Please open a ticket.'; level = $level }
        if ($text -is [byte[]]) { $text = [Text.Encoding]::UTF8.GetString($text) }
        $run = (Read-Events $text | Where-Object Type -eq 'done').Data
        Assert-That ($run.status -eq 'Completed' -and -not ($run.steps | Where-Object needsApproval)) "$level answered with $($run.modelCalls) model call(s) and no changes"
    }

    Write-Host '6. The Conductor pays within its limits and asks about the rest'
    $submit = { param($statement, $type) (& $post '/api/conductor/claims' @{ policyNumber = 'P-100'; type = $type; lossDate = (Get-Date).ToUniversalTime().AddDays(-3).ToString('yyyy-MM-dd'); statement = $statement }) | ConvertFrom-Json }
    foreach ($case in @(@{ Text = 'A fire damaged the kitchen. The repair costs $6400 in total.'; Type = 'Fire'; Expected = 'Escalated' }, @{ Text = 'My tools were stolen. The total value is $450.'; Type = 'Theft'; Expected = 'Settled' })) {
        $claim = (& $submit $case.Text $case.Type).claimId
        $text = & $post '/api/runs' @{ question = "Process claim $claim"; level = 'Conductor' }
        if ($text -is [byte[]]) { $text = [Text.Encoding]::UTF8.GetString($text) }
        $result = (Read-Events $text | Where-Object Type -eq 'done').Data.cases[0]
        # After two paid claims on this sample policy, the risk rule also sends small ones to a person.
        Assert-That ($result.status -eq $case.Expected -or ($case.Expected -eq 'Settled' -and ($result.tasks | Where-Object agent -eq 'Risk Agent').verdict -eq 'Concern')) "$claim ($($case.Type)): $($result.status)"
    }
}
Write-Host "`nAll checks passed." -ForegroundColor Green
