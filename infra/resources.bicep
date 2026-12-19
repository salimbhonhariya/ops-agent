param location string
param tags object
param token string
param apiExists bool
param mcpExists bool
param agentExists bool
param apiClientId string
param mcpClientId string
param agentClientId string
param supervisorPrincipalId string
param allowSelfApproval bool
param minReplicas int
param chatModelName string
param chatModelVersion string
param chatModelSku string
param chatCapacity int

var apiName = 'ca-api-${token}'
var mcpName = 'ca-mcp-${token}'
var agentName = 'ca-agent-${token}'

// One identity per app, so each gets only the permissions it needs.
resource apiIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = { name: 'id-api-${token}', location: location, tags: tags }
resource mcpIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = { name: 'id-mcp-${token}', location: location, tags: tags }
resource agentIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = { name: 'id-agent-${token}', location: location, tags: tags }

module monitoring 'modules/monitoring.bicep' = {
  params: { location: location, tags: tags, token: token }
}

module data 'modules/data.bicep' = {
  params: { location: location, tags: tags, token: token }
}

module ai 'modules/ai.bicep' = {
  params: {
    location: location
    tags: tags
    token: token
    chatModelName: chatModelName
    chatModelVersion: chatModelVersion
    chatModelSku: chatModelSku
    chatCapacity: chatCapacity
  }
}

module host 'modules/host.bicep' = {
  params: { location: location, tags: tags, token: token, workspaceId: monitoring.outputs.workspaceId }
}

module rbac 'modules/rbac.bicep' = {
  params: {
    apiPrincipalId: apiIdentity.properties.principalId
    mcpPrincipalId: mcpIdentity.properties.principalId
    agentPrincipalId: agentIdentity.properties.principalId
    storageName: data.outputs.storageName
    vaultName: data.outputs.vaultName
    aiName: ai.outputs.name
    registryName: host.outputs.registryName
  }
}

// These addresses are known before the apps exist, so sign-in can be set up first.
var apiUrl = 'https://${apiName}.internal.${host.outputs.defaultDomain}'
var mcpUrl = 'https://${mcpName}.${host.outputs.defaultDomain}/mcp'
var agentUrl = 'https://${agentName}.${host.outputs.defaultDomain}'

// Entra accepts this format without a verified domain.
var apiUri = 'api://${tenant().tenantId}/ops-api-${token}'
var mcpUri = 'api://${tenant().tenantId}/ops-mcp-${token}'
var createRegistrations = empty(apiClientId) || empty(mcpClientId) || empty(agentClientId)

module registrations 'modules/app-registrations.bicep' = if (createRegistrations) {
  params: {
    token: token
    apiUri: apiUri
    mcpUri: mcpUri
    agentUrl: agentUrl
    mcpPrincipalId: mcpIdentity.properties.principalId
    agentPrincipalId: agentIdentity.properties.principalId
    supervisorPrincipalId: supervisorPrincipalId
  }
}
var clientIds = {
  api: createRegistrations ? registrations!.outputs.apiClientId : apiClientId
  mcp: createRegistrations ? registrations!.outputs.mcpClientId : mcpClientId
  agent: createRegistrations ? registrations!.outputs.agentClientId : agentClientId
}

// Reachable only by the other apps in this environment.
module api 'modules/app.bicep' = {
  params: {
    location: location
    tags: union(tags, { 'azd-service-name': 'api' })
    name: apiName
    exists: apiExists
    external: false
    minReplicas: minReplicas
    environmentId: host.outputs.environmentId
    registryEndpoint: host.outputs.registryEndpoint
    identityId: apiIdentity.id
    settings: {
      AZURE_CLIENT_ID: apiIdentity.properties.clientId
      APPLICATIONINSIGHTS_CONNECTION_STRING: monitoring.outputs.appInsightsConnectionString
      Auth__TenantId: tenant().tenantId
      Auth__ClientId: clientIds.api
      Storage__BlobEndpoint: data.outputs.blobEndpoint
      Storage__Container: 'api'
    }
  }
  dependsOn: [rbac]
}

// Public, but every request needs an Entra token. The app checks it, so MCP clients get a proper 401 and not a login page.
module mcp 'modules/app.bicep' = {
  params: {
    location: location
    tags: union(tags, { 'azd-service-name': 'mcp' })
    name: mcpName
    exists: mcpExists
    external: true
    minReplicas: minReplicas
    environmentId: host.outputs.environmentId
    registryEndpoint: host.outputs.registryEndpoint
    identityId: mcpIdentity.id
    settings: {
      AZURE_CLIENT_ID: mcpIdentity.properties.clientId
      APPLICATIONINSIGHTS_CONNECTION_STRING: monitoring.outputs.appInsightsConnectionString
      Auth__TenantId: tenant().tenantId
      Auth__ClientId: clientIds.mcp
      Mcp__PublicUrl: mcpUrl
      Mcp__ApplicationIdUri: mcpUri
      Api__BaseUrl: apiUrl
      Api__Scope: '${apiUri}/.default'
    }
  }
  dependsOn: [rbac]
}

module agent 'modules/app.bicep' = {
  params: {
    location: location
    tags: union(tags, { 'azd-service-name': 'agent' })
    name: agentName
    exists: agentExists
    external: true
    minReplicas: minReplicas
    environmentId: host.outputs.environmentId
    registryEndpoint: host.outputs.registryEndpoint
    identityId: agentIdentity.id
    // Built-in sign-in: nobody reaches the agent without an account in this tenant.
    signInClientId: clientIds.agent
    signInIdentityClientId: agentIdentity.properties.clientId
    settings: {
      AZURE_CLIENT_ID: agentIdentity.properties.clientId
      APPLICATIONINSIGHTS_CONNECTION_STRING: monitoring.outputs.appInsightsConnectionString
      Auth__Mode: 'EasyAuth'
      KeyVault__Uri: data.outputs.vaultUri
      Storage__BlobEndpoint: data.outputs.blobEndpoint
      Storage__Container: 'agent'
      Ai__Endpoint: ai.outputs.endpoint
      Ai__Deployment: ai.outputs.deployment
      Mcp__Transport: 'Http'
      Mcp__Url: mcpUrl
      Mcp__Scope: '${mcpUri}/.default'
      Agent__AllowSelfApproval: string(allowSelfApproval)
    }
  }
  dependsOn: [rbac]
}

output registryEndpoint string = host.outputs.registryEndpoint
output agentUrl string = agentUrl
output mcpUrl string = mcpUrl
output mcpScope string = '${mcpUri}/.default'
output apiClientId string = clientIds.api
output mcpClientId string = clientIds.mcp
output agentClientId string = clientIds.agent
