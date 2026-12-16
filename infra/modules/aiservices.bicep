param name string = 'av-ai-${uniqueString(resourceGroup().id)}'
param location string = 'canadaeast'
param tags object = {}
@description('The custom subdomain name used to access the API. Defaults to the value of the name parameter.')
param customSubDomainName string = name
param kind string = 'AIServices'
param restoreOpenAi bool = false
param identityName string = 'av-identity-${uniqueString(resourceGroup().id)}'
param aadAdminObjectId string
@allowed([ 'User', 'ServicePrincipal' ])
param deployerPrincipalType string = 'User'
param skipLocalDevRoleAssignments bool = false
param projectName string
param appInsightsId string
@secure()
param appInsightConnectionString string
param appInsightConnectionName string
param aoaiConnectionName string

@allowed([ 'Enabled', 'Disabled' ])
param publicNetworkAccess string = 'Enabled'
param sku object = {
  name: 'S0'
}

param allowedIpRules array = []
param networkAcls object = empty(allowedIpRules) ? {
  defaultAction: 'Allow'
} : {
  ipRules: allowedIpRules
  defaultAction: 'Deny'
}
param embeddingModelName string = 'embedding'
param embeddingDeploymentName string = ''
param embeddingDeploymentVersion string = ''
param embeddingDeploymentCapacity int = 0
param embeddingSkuName string = ''
param imageModelName string = ''
param imageDeploymentName string = 'gpt-image-2'
param imageDeploymentVersion string = ''
param imageDeploymentCapacity int = 0
param imageSkuName string = ''
param imageModelFormat string = 'OpenAI'
@description('Model router version; empty skips the deployment (preup found no quota).')
param modelRouterDeploymentVersion string = ''
param modelRouterSkuName string = 'GlobalStandard'
param modelRouterDeploymentName string = 'model-router'
@description('gpt-6-luna version for the Decisions API; empty skips the deployment (preup found no quota).')
param decisionDeploymentVersion string = ''
param decisionSkuName string = 'GlobalStandard'
param decisionDeploymentName string = 'decision'
@description('RAI policy for the model router deployment; empty uses the account default.')
param modelRouterRaiPolicyName string = ''
var embedding = {
  modelName: !empty(embeddingModelName) ? embeddingModelName : 'text-embedding-ada-002'
  deploymentName: !empty(embeddingDeploymentName) ? embeddingDeploymentName : 'embedding'
  deploymentVersion: !empty(embeddingDeploymentVersion) ? embeddingDeploymentVersion : '2'
  deploymentCapacity: embeddingDeploymentCapacity != 0 ? embeddingDeploymentCapacity : 30
  embeddingSkuName: !empty(embeddingSkuName) ? embeddingSkuName : 'Standard'
}
var imageModel = {
  modelName: !empty(imageModelName) ? imageModelName : ''
  deploymentName: !empty(imageDeploymentName) ? imageDeploymentName : 'image'
  deploymentVersion: !empty(imageDeploymentVersion) ? string(imageDeploymentVersion) : ''
  deploymentCapacity: imageDeploymentCapacity != 0 ? imageDeploymentCapacity : 1
  imageSkuName: !empty(imageSkuName) ? imageSkuName : 'Standard'
  format: !empty(imageModelFormat) ? imageModelFormat : 'OpenAI'
}
param openAiHost string = 'azure'
param chatGptModelName string = ''
param chatGptDeploymentName string = 'chat'
param chatGptDeploymentVersion string = ''
param chatGptDeploymentCapacity int = 0
param chatGptSkuName string = ''
var chatGpt = {
  modelName: !empty(chatGptModelName) ? chatGptModelName : startsWith(openAiHost, 'azure') ? 'gpt-35-turbo' : 'gpt-3.5-turbo'
  deploymentName: !empty(chatGptDeploymentName) ? chatGptDeploymentName : 'chat'
  deploymentVersion: !empty(chatGptDeploymentVersion) ? chatGptDeploymentVersion : '0613'
  deploymentCapacity: chatGptDeploymentCapacity != 0 ? chatGptDeploymentCapacity : 30
  skuName: !empty(chatGptSkuName) ? chatGptSkuName : 'Standard'
}

var deployments = [
  {
    name: chatGpt.deploymentName
    model: {
      format: 'OpenAI'
      name: chatGpt.modelName
      version: chatGpt.deploymentVersion
    }
    sku: {
      name: chatGpt.skuName
      capacity: chatGpt.deploymentCapacity
    }
  }
  {
    name: embedding.deploymentName
    model: {
      format: 'OpenAI'
      name: embedding.modelName
      version: embedding.deploymentVersion
    }
    sku: {
      name: embedding.embeddingSkuName
      capacity: embedding.deploymentCapacity
    }
  }
]

var imageDeployment = !empty(imageModel.modelName) && !empty(imageModel.deploymentVersion) ? [
  {
    name: imageModel.deploymentName
    model: {
      format: imageModel.format
      name: imageModel.modelName
      version: imageModel.deploymentVersion
    }
    sku: {
      name: imageModel.imageSkuName
      capacity: imageModel.deploymentCapacity
    }
  }
] : []

var modelRouterDeployment = !empty(modelRouterDeploymentVersion) ? [
  {
    name: modelRouterDeploymentName
    model: {
      format: 'OpenAI'
      name: 'model-router'
      version: modelRouterDeploymentVersion
    }
    sku: {
      name: modelRouterSkuName
      capacity: 10
    }
    raiPolicyName: modelRouterRaiPolicyName
    routing: {
      mode: 'balanced'
    }
  }
] : []

var decisionDeployment = !empty(decisionDeploymentVersion) ? [
  {
    name: decisionDeploymentName
    model: {
      format: 'OpenAI'
      name: 'gpt-6-luna'
      version: decisionDeploymentVersion
    }
    sku: {
      name: decisionSkuName
      capacity: 10
    }
    raiPolicyName: ''
  }
] : []

var allDeployments = concat(deployments, imageDeployment, modelRouterDeployment, decisionDeployment)

resource azidentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: identityName
}

// Microsoft Foundry resource (AIServices kind enables access to broader model catalog, agents, and Foundry Tools)
// Uses latest 2025-06-01 API with allowProjectManagement for full Foundry capabilities
// defaultProject enables the "New Foundry" portal experience by designating the default project
// SystemAssigned identity is required alongside UserAssigned so Foundry can manage its internal
// Key Vault workspace identity — needed for ApiKey-type project connections (e.g. AppInsights tracing).
resource account 'Microsoft.CognitiveServices/accounts@2025-06-01' = {
  name: name
  location: location
  tags: tags
  kind: kind
  identity: {
    type: 'SystemAssigned, UserAssigned'
    userAssignedIdentities: {
      '${azidentity.id}': {}
    }
  }
  properties: {
    customSubDomainName: customSubDomainName
    publicNetworkAccess: publicNetworkAccess
    networkAcls: networkAcls
    disableLocalAuth: true // Enforce Entra ID authentication only
    dynamicThrottlingEnabled: false
    restrictOutboundNetworkAccess: false
    restore: restoreOpenAi
    allowProjectManagement: true // Required for Microsoft Foundry features (projects, agents, broader model catalog)
    defaultProject: projectName // Sets the default Foundry project, enabling the New Foundry portal experience
  }
  sku: sku
}

module eshopChatGuardrails 'eshop-chat-guardrails.bicep' = {
  name: 'eshop-chat-guardrails'
  params: {
    accountName: account.name
  }
}

// Connections are scoped to the project so they are isolated per-project rather than shared at
// the account level. Project-scoped connections are visible only within this project's context.
resource aiServiceConnection 'Microsoft.CognitiveServices/accounts/projects/connections@2025-06-01' = {
  name: aoaiConnectionName
  parent: aiProject
  properties: {
    category: 'AzureOpenAI'
    authType: 'AAD'
    isSharedToAll: true
    target: account.properties.endpoints['OpenAI Language Model Instance API']
    metadata: {
      ApiType: 'azure'
      ResourceId: account.id
    }
  }
}

// No project AzureStorageAccount connection: Foundry cloud evaluations would write datasets and
// results there from outside the VNet, and the application storage account denies public access.
// Without one, Foundry uses Microsoft-managed storage. A private BYO evaluation store requires the
// network-isolated evaluation setup:
// https://learn.microsoft.com/azure/foundry/concepts/evaluation-regions-limits-virtual-network#bring-your-own-storage

// Connects the Foundry resource to Application Insights for the portal Tracing experience.
// Must be at the ACCOUNT level (not project) per Microsoft docs: "Associate a resource once per Foundry resource"
// so tracing is available in all projects within the resource.
// Requires the account to have a SystemAssigned identity so Foundry can store the ApiKey in
// its internally managed Key Vault workspace identity.
// Reference: https://github.com/microsoft-foundry/foundry-samples/blob/main/infrastructure/infrastructure-setup-bicep/01-connections/connection-application-insights.bicep
resource appInsightsConnection 'Microsoft.CognitiveServices/accounts/connections@2025-06-01' = {
  name: appInsightConnectionName
  parent: account
  dependsOn: [
    eshopChatGuardrails
  ]
  properties: {
    category: 'AppInsights'
    authType: 'ApiKey'
    isSharedToAll: true
    target: appInsightsId
    credentials: {
      key: appInsightConnectionString
    }
    metadata: {
      ApiType: 'Azure'
      ResourceId: appInsightsId
    }
  }
}

// Microsoft Foundry Project (organizes work, provides access management and data isolation)
// Projects are containers for agents, model deployments, and other Foundry resources
resource aiProject 'Microsoft.CognitiveServices/accounts/projects@2025-06-01' = {
  name: projectName
  parent: account
  // Foundry child writes share the parent operation lock, including connections/RAI.
  dependsOn: [
    appInsightsConnection
  ]
  location: location
  identity: {
    type: 'SystemAssigned, UserAssigned'
    userAssignedIdentities: {
      '${azidentity.id}': {}
    }
  }
  properties: {
    description: 'AI Foundry Project for AI Foundry Demo'
    displayName: 'AI Foundry Demo Project'
  }
}

// Memory Stores use the project's own identity to access chat and embedding models.
resource memoryProjectUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(account.id, aiProject.id, '53ca6127-db72-4b80-b1b0-d745d6d5456d')
  scope: account
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '53ca6127-db72-4b80-b1b0-d745d6d5456d')
    principalId: aiProject.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// Runtime inference must not grant model-deployment or RAI-policy administration.
resource openAiUserRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = {
  name: guid(account.id, azidentity.id, '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd')
  scope: account
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd') // Cognitive Services OpenAI User
    principalId: azidentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// Grant the managed identity Azure AI Developer role for Foundry Agents API access
// Required for: reading agent definitions (agents/read), invoking agents, and using the Responses API with MCP tools
// Role: Azure AI Developer (64702f94-c441-49e6-a78b-ef80e0188fee)
// Without this role, services using this identity (such as the Function App) cannot call GET /api/projects/{name}/agents/{agentId}
resource aiDeveloperRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = {
  name: guid(account.id, azidentity.id, '64702f94-c441-49e6-a78b-ef80e0188fee')
  scope: account
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '64702f94-c441-49e6-a78b-ef80e0188fee') // Azure AI Developer
    principalId: azidentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// Grant Azure AI Developer to the configured deployer for local or GitHub-hosted access
resource aiDeveloperLocalRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = if (!skipLocalDevRoleAssignments) {
  name: guid(account.id, aadAdminObjectId, '64702f94-c441-49e6-a78b-ef80e0188fee')
  scope: account
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '64702f94-c441-49e6-a78b-ef80e0188fee') // Azure AI Developer
    principalId: aadAdminObjectId
    principalType: deployerPrincipalType
  }
}

// Grant the configured deployer data-plane access for local development or GitHub deployment
// Enables DefaultAzureCredential (az login) to call Microsoft Foundry deployments
// Uses deterministic GUID to maintain idempotency across deployments
resource openAiUserLocalRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = if (!skipLocalDevRoleAssignments) {
  name: guid(account.id, aadAdminObjectId, 'a001fd3d-188f-4b5d-821b-7da978bf7442')
  scope: account
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a001fd3d-188f-4b5d-821b-7da978bf7442') // Cognitive Services OpenAI Contributor
    principalId: aadAdminObjectId
    principalType: deployerPrincipalType
  }
}

// ── Project-scoped role assignments ──────────────────────────────────────────
// The Agents data-plane API (AIServices/agents/write) requires roles at the project scope.
// Account-level roles do NOT cascade to project data-plane operations.

// Grant Azure AI Developer on the project to the managed identity (for runtime agent invocation)
resource aiDeveloperProjectRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = {
  name: guid(aiProject.id, azidentity.id, '64702f94-c441-49e6-a78b-ef80e0188fee')
  scope: aiProject
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '64702f94-c441-49e6-a78b-ef80e0188fee') // Azure AI Developer
    principalId: azidentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// Grant Azure AI Developer on the project to the configured deployer (for agent creation)
resource aiDeveloperLocalProjectRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = if (!skipLocalDevRoleAssignments) {
  name: guid(aiProject.id, aadAdminObjectId, '64702f94-c441-49e6-a78b-ef80e0188fee')
  scope: aiProject
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '64702f94-c441-49e6-a78b-ef80e0188fee') // Azure AI Developer
    principalId: aadAdminObjectId
    principalType: deployerPrincipalType
  }
}

// Grant Cognitive Services OpenAI Contributor on the project to the configured deployer
resource openAiUserLocalProjectRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = if (!skipLocalDevRoleAssignments) {
  name: guid(aiProject.id, aadAdminObjectId, 'a001fd3d-188f-4b5d-821b-7da978bf7442')
  scope: aiProject
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a001fd3d-188f-4b5d-821b-7da978bf7442') // Cognitive Services OpenAI Contributor
    principalId: aadAdminObjectId
    principalType: deployerPrincipalType
  }
}

// This preview built-in is broader than the former project-scoped AIServices/* custom role.
resource foundryAgentsProjectMiRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = {
  name: guid(aiProject.id, azidentity.id, '19c28022-e58e-450d-a464-0b2a53034789')
  scope: aiProject
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '19c28022-e58e-450d-a464-0b2a53034789') // Cognitive Services Data Contributor (Preview)
    principalId: azidentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// Grant the same project-scoped built-in data role to the configured deployer.
resource foundryAgentsProjectUserRoleAssignment 'Microsoft.Authorization/roleAssignments@2020-04-01-preview' = if (!skipLocalDevRoleAssignments) {
  name: guid(aiProject.id, aadAdminObjectId, '19c28022-e58e-450d-a464-0b2a53034789')
  scope: aiProject
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '19c28022-e58e-450d-a464-0b2a53034789') // Cognitive Services Data Contributor (Preview)
    principalId: aadAdminObjectId
    principalType: deployerPrincipalType
  }
}

// Deploy models to Microsoft Foundry resource using latest API
// Models deployed here are accessible via Azure AI Model Inference API endpoint
// Wait for project connections too: all account child writes share the parent lock.
@batchSize(1)
resource deployment 'Microsoft.CognitiveServices/accounts/deployments@2025-12-01' = [for deployment in allDeployments: {
  parent: account
  name: deployment.name
  properties: {
    model: deployment.model
    raiPolicyName: empty(deployment.?raiPolicyName ?? '') ? null : deployment.raiPolicyName
    routing: deployment.?routing
  }
  sku: deployment.sku
  dependsOn: [aiServiceConnection]
}]

output endpoint string = account.properties.endpoint
output id string = account.id
output name string = account.name
output projectResourceId string = aiProject.id
output projectName string = aiProject.name
output serviceName string = account.name
output projectEndpoint string = aiProject.properties.endpoints['AI Foundry API']
output PrincipalId string = azidentity.properties.principalId
output accountPrincipalId string = azidentity.properties.principalId
output projectPrincipalId string = azidentity.properties.principalId
// Empty when preup found no image model quota, so callers can treat image generation as unavailable.
output imageDeploymentName string = empty(imageDeployment) ? '' : imageModel.deploymentName
// Empty when the optional deployment was skipped; callers fall back to the chat deployment / no gate.
output modelRouterDeploymentName string = empty(modelRouterDeployment) ? '' : modelRouterDeploymentName
output decisionDeploymentName string = empty(decisionDeployment) ? '' : decisionDeploymentName
