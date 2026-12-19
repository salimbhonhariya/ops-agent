extension microsoftGraphV1

// Three registrations, because each service accepts only tokens made for it:
//   agent: people sign in here     mcp: the agent and MCP clients call it     api: only the MCP server calls it
param token string
param apiUri string
param mcpUri string
param agentUrl string
param mcpPrincipalId string
param agentPrincipalId string
param supervisorPrincipalId string

var ids = {
  knowledgeRead: guid(apiUri, 'Knowledge.Read')
  knowledgeAct: guid(apiUri, 'Knowledge.Act')
  mcpRead: guid(mcpUri, 'Mcp.Read')
  mcpAct: guid(mcpUri, 'Mcp.Act')
  scopeRead: guid(mcpUri, 'mcp.read scope')
  scopeAct: guid(mcpUri, 'mcp.act scope')
  supervisor: guid(agentUrl, 'Agent.Supervisor')
}
var azureCli = '04b07795-8ddb-461a-bbee-02f9e1bf7b46'

resource api 'Microsoft.Graph/applications@v1.0' = {
  uniqueName: 'ops-api-${token}'
  displayName: 'Ops Agent - Knowledge API (${token})'
  signInAudience: 'AzureADMyOrg'
  identifierUris: [apiUri]
  api: { requestedAccessTokenVersion: 2 }
  appRoles: [
    { id: ids.knowledgeRead, value: 'Knowledge.Read', displayName: 'Read knowledge', description: 'Search and read documents and tickets.', allowedMemberTypes: ['Application'], isEnabled: true }
    { id: ids.knowledgeAct, value: 'Knowledge.Act', displayName: 'Perform actions', description: 'Create tickets and change document status.', allowedMemberTypes: ['Application'], isEnabled: true }
  ]
}

resource mcp 'Microsoft.Graph/applications@v1.0' = {
  uniqueName: 'ops-mcp-${token}'
  displayName: 'Ops Agent - MCP server (${token})'
  signInAudience: 'AzureADMyOrg'
  identifierUris: [mcpUri]
  appRoles: [
    { id: ids.mcpRead, value: 'Mcp.Read', displayName: 'Use read-only tools', description: 'For apps: list and call read-only tools.', allowedMemberTypes: ['Application'], isEnabled: true }
    { id: ids.mcpAct, value: 'Mcp.Act', displayName: 'Use action tools', description: 'Call tools that change something.', allowedMemberTypes: ['Application', 'User'], isEnabled: true }
  ]
  api: {
    requestedAccessTokenVersion: 2
    oauth2PermissionScopes: [
      {
        id: ids.scopeRead
        value: 'mcp.read'
        type: 'User'
        isEnabled: true
        adminConsentDisplayName: 'Use read-only tools'
        adminConsentDescription: 'Lets the client use read-only tools for the signed-in person.'
        userConsentDisplayName: 'Use read-only tools'
        userConsentDescription: 'Lets the client look things up for you.'
      }
      {
        id: ids.scopeAct
        value: 'mcp.act'
        type: 'User'
        isEnabled: true
        adminConsentDisplayName: 'Use action tools'
        adminConsentDescription: 'Lets the client use action tools, if the signed-in person has the Mcp.Act role.'
        userConsentDisplayName: 'Use action tools'
        userConsentDescription: 'Lets the client make changes for you, if you are allowed to.'
      }
    ]
    // Lets 'az account get-access-token' get a token for Claude Code. Actions still need the Mcp.Act role.
    preAuthorizedApplications: [{ appId: azureCli, delegatedPermissionIds: [ids.scopeRead, ids.scopeAct] }]
  }
}

resource agent 'Microsoft.Graph/applications@v1.0' = {
  uniqueName: 'ops-agent-${token}'
  displayName: 'Ops Agent (${token})'
  signInAudience: 'AzureADMyOrg'
  web: {
    redirectUris: ['${agentUrl}/.auth/login/aad/callback']
    implicitGrantSettings: { enableIdTokenIssuance: true }
  }
  appRoles: [
    { id: ids.supervisor, value: 'Agent.Supervisor', displayName: 'Supervisor', description: 'Approve or decline actions.', allowedMemberTypes: ['User'], isEnabled: true }
  ]

  // The app's managed identity stands in for a client secret.
  resource credential 'federatedIdentityCredentials@v1.0' = {
    name: '${agent.uniqueName}/managed-identity'
    audiences: ['api://AzureADTokenExchange']
    issuer: '${environment().authentication.loginEndpoint}${tenant().tenantId}/v2.0'
    subject: agentPrincipalId
  }
}

// Assignment required: Entra gives out tokens for the API only to apps that were granted a role.
resource apiPrincipal 'Microsoft.Graph/servicePrincipals@v1.0' = { appId: api.appId, appRoleAssignmentRequired: true }
resource mcpPrincipal 'Microsoft.Graph/servicePrincipals@v1.0' = { appId: mcp.appId }
resource agentPrincipal 'Microsoft.Graph/servicePrincipals@v1.0' = { appId: agent.appId }

resource mcpToApi 'Microsoft.Graph/appRoleAssignedTo@v1.0' = [for role in [ids.knowledgeRead, ids.knowledgeAct]: {
  appRoleId: role
  principalId: mcpPrincipalId
  resourceId: apiPrincipal.id
}]

resource agentToMcp 'Microsoft.Graph/appRoleAssignedTo@v1.0' = [for role in [ids.mcpRead, ids.mcpAct]: {
  appRoleId: role
  principalId: agentPrincipalId
  resourceId: mcpPrincipal.id
}]

resource firstSupervisor 'Microsoft.Graph/appRoleAssignedTo@v1.0' = if (!empty(supervisorPrincipalId)) {
  appRoleId: ids.supervisor
  principalId: supervisorPrincipalId
  resourceId: agentPrincipal.id
}

output apiClientId string = api.appId
output mcpClientId string = mcp.appId
output agentClientId string = agent.appId
