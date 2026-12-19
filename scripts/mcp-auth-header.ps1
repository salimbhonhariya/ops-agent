# Prints the sign-in header for the MCP server in Azure, using your 'az login'.
# Claude Code runs this whenever it connects ("headersHelper"), so no token is ever saved.
param([Parameter(Mandatory)][string]$Scope)   # from: azd env get-value MCP_SCOPE
$token = az account get-access-token --scope $Scope --query accessToken --output tsv
if ($LASTEXITCODE -ne 0 -or -not $token) { [Console]::Error.WriteLine("Could not get a token. Run: az login --scope $Scope"); exit 1 }
@{ Authorization = "Bearer $token" } | ConvertTo-Json -Compress
