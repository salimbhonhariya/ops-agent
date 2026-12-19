// Every Azure permission in the system, each limited to the smallest scope that works.
param apiPrincipalId string
param mcpPrincipalId string
param agentPrincipalId string
param storageName string
param vaultName string
param aiName string
param registryName string

var roles = {
  blobDataContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  keyVaultSecretsUser: '4633458b-17de-408a-b874-0445c86b69e6'
  openAiUser: '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd'
  acrPull: '7f951dda-4ed3-4680-a7ca-43fe172d538d'
}

resource storage 'Microsoft.Storage/storageAccounts@2024-01-01' existing = {
  name: storageName
  resource blobs 'blobServices' existing = {
    name: 'default'
    resource api 'containers' existing = { name: 'api' }
    resource agent 'containers' existing = { name: 'agent' }
  }
}
resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = { name: vaultName }
resource ai 'Microsoft.CognitiveServices/accounts@2026-11-01' existing = { name: aiName }
resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = { name: registryName }

// Each app can use only its own container, so the agent can't edit the audit log.
resource apiState 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage::blobs::api.id, apiPrincipalId, roles.blobDataContributor)
  scope: storage::blobs::api
  properties: { principalId: apiPrincipalId, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.blobDataContributor) }
}

resource agentState 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage::blobs::agent.id, agentPrincipalId, roles.blobDataContributor)
  scope: storage::blobs::agent
  properties: { principalId: agentPrincipalId, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.blobDataContributor) }
}

resource agentModel 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(ai.id, agentPrincipalId, roles.openAiUser)
  scope: ai
  properties: { principalId: agentPrincipalId, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.openAiUser) }
}

resource agentSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, agentPrincipalId, roles.keyVaultSecretsUser)
  scope: vault
  properties: { principalId: agentPrincipalId, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsUser) }
}

resource pullAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for id in [apiPrincipalId, mcpPrincipalId, agentPrincipalId]: {
  name: guid(registry.id, id, roles.acrPull)
  scope: registry
  properties: { principalId: id, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.acrPull) }
}]
