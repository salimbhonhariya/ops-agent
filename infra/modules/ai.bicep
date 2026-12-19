param location string
param tags object
param token string
param chatModelName string
param chatModelVersion string
param chatModelSku string
param chatCapacity int

// A Microsoft Foundry resource, used through its OpenAI-compatible endpoint.
resource foundry 'Microsoft.CognitiveServices/accounts@2026-11-01' = {
  name: 'ai-${token}'
  location: location
  tags: tags
  kind: 'AIServices'
  sku: { name: 'S0' }
  identity: { type: 'SystemAssigned' }
  properties: {
    customSubDomainName: 'ai-${token}' // needed for Entra ID sign-in
    disableLocalAuth: true // no API keys
    allowProjectManagement: true
    publicNetworkAccess: 'Enabled'
  }

  resource chat 'deployments' = {
    name: 'chat'
    sku: { name: chatModelSku, capacity: chatCapacity }
    properties: {
      model: { format: 'OpenAI', name: chatModelName, version: chatModelVersion }
      versionUpgradeOption: 'OnceCurrentVersionExpired'
    }
  }
}

output name string = foundry.name
output endpoint string = 'https://${foundry.name}.openai.azure.com/'
output deployment string = foundry::chat.name
