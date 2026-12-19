targetScope = 'subscription'

@description('Name of the azd environment. Used in resource names and tags.')
@minLength(1)
@maxLength(40)
param environmentName string

param location string

@description('Set by azd: whether each container app already exists, so provisioning keeps its current image.')
param apiExists bool = false
param mcpExists bool = false
param agentExists bool = false

@description('Client IDs of existing Entra app registrations. Leave all three empty to create them, which needs permission to create app registrations and grant app roles.')
param apiClientId string = ''
param mcpClientId string = ''
param agentClientId string = ''

@description('User object ID of the first supervisor. azd fills in the person running it. Used only when the app registrations are created.')
param supervisorPrincipalId string = ''

@description('Off: whoever asked for an action cannot also approve it.')
param allowSelfApproval bool = true

@description('0 costs less, but the first request after a quiet period is slow.')
@minValue(0)
param minReplicas int = 1

@description('Check availability, quota and retirement dates for your region before changing.')
param chatModelName string = 'gpt-5.4-mini'
param chatModelVersion string = '2026-03-17'

@description('DataZoneStandard keeps processing inside the US or EU. GlobalStandard may use any region.')
param chatModelSku string = 'DataZoneStandard'

@description('Chat capacity, in thousands of tokens per minute.')
param chatCapacity int = 30

var tags = { 'azd-env-name': environmentName }

resource group 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-${environmentName}'
  location: location
  tags: tags
}

module resources 'resources.bicep' = {
  scope: group
  params: {
    location: location
    tags: tags
    token: toLower(uniqueString(subscription().id, environmentName, location))
    apiExists: apiExists
    mcpExists: mcpExists
    agentExists: agentExists
    apiClientId: apiClientId
    mcpClientId: mcpClientId
    agentClientId: agentClientId
    supervisorPrincipalId: supervisorPrincipalId
    allowSelfApproval: allowSelfApproval
    minReplicas: minReplicas
    chatModelName: chatModelName
    chatModelVersion: chatModelVersion
    chatModelSku: chatModelSku
    chatCapacity: chatCapacity
  }
}

output AZURE_RESOURCE_GROUP string = group.name
output AZURE_CONTAINER_REGISTRY_ENDPOINT string = resources.outputs.registryEndpoint
output AGENT_URL string = resources.outputs.agentUrl
output MCP_URL string = resources.outputs.mcpUrl
output MCP_SCOPE string = resources.outputs.mcpScope
output API_CLIENT_ID string = resources.outputs.apiClientId
output MCP_CLIENT_ID string = resources.outputs.mcpClientId
output AGENT_CLIENT_ID string = resources.outputs.agentClientId
