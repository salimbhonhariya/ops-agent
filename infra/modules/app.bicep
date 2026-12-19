param location string
param tags object
param name string
param exists bool
param external bool
param minReplicas int
param environmentId string
param registryEndpoint string
param identityId string
param settings object

@description('Turns on built-in Entra sign-in for people.')
param signInClientId string = ''
param signInIdentityClientId string = ''
var signIn = !empty(signInClientId)

// Not a secret: built-in auth reads the managed identity's client ID from this setting
// and uses that identity in place of a client secret.
var signInSetting = 'override-use-mi-fic-assertion-client-id'

// azd deploys the image separately, so keep the running one when provisioning again.
module current 'current-image.bicep' = { name: '${name}-image', params: { exists: exists, name: name } }

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: name
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identityId}': {} } }
  properties: {
    managedEnvironmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: { external: external, targetPort: 8080, transport: 'auto', allowInsecure: false }
      registries: [{ server: registryEndpoint, identity: identityId }]
      #disable-next-line use-secure-value-for-secure-inputs // a client ID, not a secret
      secrets: signIn ? [{ name: signInSetting, value: signInIdentityClientId }] : []
    }
    template: {
      containers: [
        {
          name: 'app'
          image: empty(current.outputs.image) ? 'mcr.microsoft.com/azuredocs/containerapps-helloworld:latest' : current.outputs.image
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: [for item in items(settings): { name: item.key, value: string(item.value) }]
          // The placeholder image has no health endpoints.
          probes: empty(current.outputs.image) ? [] : [
            { type: 'Liveness', httpGet: { path: '/healthz', port: 8080 }, periodSeconds: 20 }
            { type: 'Readiness', httpGet: { path: '/readyz', port: 8080 }, periodSeconds: 10, failureThreshold: 30 }
          ]
        }
      ]
      scale: { minReplicas: minReplicas, maxReplicas: 3, rules: [{ name: 'http', http: { metadata: { concurrentRequests: '30' } } }] }
    }
  }
}

resource auth 'Microsoft.App/containerApps/authConfigs@2024-10-02-preview' = if (signIn) {
  parent: app
  name: 'current'
  properties: {
    platform: { enabled: true }
    globalValidation: { redirectToProvider: 'azureactivedirectory', unauthenticatedClientAction: 'RedirectToLoginPage' }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: signInClientId
          clientSecretSettingName: signInSetting
          openIdIssuer: '${environment().authentication.loginEndpoint}${tenant().tenantId}/v2.0'
        }
        validation: { defaultAuthorizationPolicy: { allowedApplications: [] } }
      }
    }
    login: { tokenStore: { enabled: false } }
  }
}
