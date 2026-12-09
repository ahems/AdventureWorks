targetScope = 'resourceGroup'
param resourceToken string = toLower(uniqueString(resourceGroup().id, environmentName, location))
param environmentName string
param foundryname string
param identityName string = 'av-identity-${resourceToken}'
param appInsightsName string = 'av-appinsights-${toLower(resourceToken)}'
param workspaceName string = 'av-workspace-${toLower(resourceToken)}'
param acrName string = 'avacr${toLower(resourceToken)}'
param sqlServerName string = 'av-sql-${toLower(resourceToken)}'
param diagnosticsName string = 'acr-diagnostics-${toLower(resourceToken)}'
param keyVaultName string = 'av-kv-${toLower(resourceToken)}'
param foundryLocation string = resourceGroup().location
param location string = resourceGroup().location
// Static Web Apps is only available in these regions; use the main location when it is one
// of them, otherwise eastus2.
@allowed([
  'westus2'
  'centralus'
  'eastus2'
  'westeurope'
  'eastasia'
])
param staticWebAppLocation string = contains([
  'westus2'
  'centralus'
  'eastus2'
  'westeurope'
  'eastasia'
], location) ? location : 'eastus2'
param adminUserEnabled bool = false
param aadAdminObjectId string
@description('Wether to restore the OpenAI service or not. If set to true, the OpenAI service will be restored from a soft-deleted backup. Use this only if you have previously deleted the OpenAI service created with this script, as you will need to restore it.')
param restoreOpenAi bool
param useFreeLimit bool
param chatGptModelName string
param chatGptDeploymentName string = 'chat'
param chatGptDeploymentVersion string
param chatGptSkuName string
param availableChatGptDeploymentCapacity int
param embeddingModelName string
param embeddingDeploymentName string = 'embedding'
param embeddingDeploymentVersion string
param embeddingSkuName string
param availableEmbeddingDeploymentCapacity int
param imageModelName string = ''
param imageDeploymentName string = 'gpt-image-2'
param imageDeploymentVersion string = ''
param imageSkuName string = ''
param availableImageDeploymentCapacity int = 0
param imageModelFormat string = 'OpenAI'
// Optional Ignite model deployments; preup.sh leaves the version empty when quota is unavailable.
param modelRouterDeploymentVersion string = ''
param modelRouterSkuName string = 'GlobalStandard'
param decisionDeploymentVersion string = ''
param decisionSkuName string = 'GlobalStandard'
@description('Deploy the Azure Monitor health model for the three user journeys.')
param enableHealthModel bool = true
// Generate a short, unique revision suffix per deployment to avoid conflicts
param revisionSuffix string = toLower(substring(replace(newGuid(),'-',''), 0, 8))
param AIServicesKind string = 'AIServices'
param publicNetworkAccess string = 'Enabled'
param sqlDatabaseName string
param skipLocalDevRoleAssignments bool = false
@allowed([ 'User', 'ServicePrincipal' ])
param deployerPrincipalType string = 'User'
@description('Optional native Azure Monitor Grafana dashboard/definition. No Managed Grafana instance is created.')
param enableMonitoringGrafana bool = true
@description('Optional existing Azure Monitor action group resource ID; empty means portal alerts only.')
param monitoringActionGroupId string = ''

var monitoringWorkbookId = resourceId('Microsoft.Insights/workbooks', guid(resourceGroup().id, 'adventureworks-monitoring'))
var monitoringWorkbookUrl = 'https://portal.azure.com/#resource${monitoringWorkbookId}'
var monitoringGrafanaId = resourceId('Microsoft.Dashboard/dashboards', 'aw-monitoring-${resourceToken}')
var monitoringGrafanaUrl = enableMonitoringGrafana ? 'https://portal.azure.com/#resource${monitoringGrafanaId}' : ''
var monitoringApplicationInsightsUrl = 'https://portal.azure.com/#resource${resourceId('Microsoft.Insights/components', appInsightsName)}'
var monitoringSqlId = resourceId('Microsoft.Sql/servers/databases', sqlServerName, sqlDatabaseName)
var monitoringFunctionsId = resourceId('Microsoft.Web/sites', 'av-func-${resourceToken}')
// Standard native metrics only, including Flex-specific CPU; no copied AllMetrics stream.
var monitoringMetricResources = [
  { id: 'sql-cpu', resourceId: monitoringSqlId, metric: 'cpu_percent', aggregation: 'Maximum', unit: 'percent', limit: 100 }
  { id: 'sql-data-io', resourceId: monitoringSqlId, metric: 'physical_data_read_percent', aggregation: 'Maximum', unit: 'percent', limit: 100 }
  { id: 'sql-storage', resourceId: monitoringSqlId, metric: 'storage_percent', aggregation: 'Maximum', unit: 'percent', limit: 100 }
  { id: 'sql-workers', resourceId: monitoringSqlId, metric: 'workers_percent', aggregation: 'Maximum', unit: 'percent', limit: 100 }
  { id: 'blob-latency', resourceId: '${storage.outputs.storageAccountId}/blobServices/default', metric: 'SuccessE2ELatency', aggregation: 'Average', unit: 'milliseconds' }
  { id: 'queue-latency', resourceId: '${storage.outputs.storageAccountId}/queueServices/default', metric: 'SuccessE2ELatency', aggregation: 'Average', unit: 'milliseconds' }
  { id: 'table-latency', resourceId: '${storage.outputs.storageAccountId}/tableServices/default', metric: 'SuccessE2ELatency', aggregation: 'Average', unit: 'milliseconds' }
  { id: 'dab-cpu', resourceId: resourceId('Microsoft.App/containerApps', 'av-api-${resourceToken}'), metric: 'UsageNanoCores', aggregation: 'Maximum', unit: 'nanocores', limit: 2000000000 }
  { id: 'mcp-memory', resourceId: resourceId('Microsoft.App/containerApps', 'av-mcp-${resourceToken}'), metric: 'WorkingSetBytes', aggregation: 'Maximum', unit: 'bytes', limit: 2147483648 }
  { id: 'functions-cpu', resourceId: monitoringFunctionsId, metric: 'CpuPercentage', aggregation: 'Average', unit: 'percent', limit: 100 }
  { id: 'functions-on-demand', resourceId: monitoringFunctionsId, metric: 'OnDemandFunctionExecutionCount', aggregation: 'Total', unit: 'count' }
  { id: 'foundry-requests', resourceId: resourceId('Microsoft.CognitiveServices/accounts', foundryname), metric: 'AzureOpenAIRequests', aggregation: 'Total', unit: 'count' }
  { id: 'webpubsub-connections', resourceId: resourceId('Microsoft.SignalRService/webPubSub', 'av-wps-${resourceToken}'), metric: 'TotalConnectionCount', aggregation: 'Maximum', unit: 'count', limit: 20 }
  { id: 'webpubsub-connection-quota', resourceId: resourceId('Microsoft.SignalRService/webPubSub', 'av-wps-${resourceToken}'), metric: 'ConnectionQuotaUtilization', aggregation: 'Maximum', unit: 'percent', limit: 100 }
  { id: 'keyvault-availability', resourceId: resourceId('Microsoft.KeyVault/vaults', keyVaultName), metric: 'Availability', aggregation: 'Average', unit: 'percent' }
]

// Agent tool loops resend their growing context every round, so one order-generation run can
// exceed 45K TPM on its own. Keep the 10% share but give chat a 150K TPM floor, capped at quota.
var chatGptDeploymentCapacity = min(availableChatGptDeploymentCapacity, max(availableChatGptDeploymentCapacity / 10, 150))
var embeddingDeploymentCapacity = availableEmbeddingDeploymentCapacity / 10
var imageDeploymentCapacity = availableImageDeploymentCapacity > 0 ? availableImageDeploymentCapacity / 10 : 0

module identity 'modules/identity.bicep' = {
  name: 'Deploy-User-Managed-Identity'
  params: {
    identityName: identityName
    location: location
  }
}

resource seedIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'av-seed-identity-${resourceToken}'
  location: location
}

module keyvault 'modules/keyvault.bicep' = {
  name: 'Deploy-Key-Vault'
  params: {
    keyVaultName: keyVaultName
    location: location
    runtimeIdentityPrincipalId: identity.outputs.principalId
    virtualNetworkId: sqlPrivateNetwork.outputs.virtualNetworkId
    privateEndpointSubnetId: sqlPrivateNetwork.outputs.privateEndpointSubnetId
  }
}

module storage 'modules/storage.bicep' = {
  name: 'Deploy-Storage-Account'
  params: {
    location: location
    identityId: identity.outputs.principalId
    aadAdminObjectId: aadAdminObjectId
    deployerPrincipalType: deployerPrincipalType
    virtualNetworkId: sqlPrivateNetwork.outputs.virtualNetworkId
    privateEndpointSubnetId: sqlPrivateNetwork.outputs.privateEndpointSubnetId
  }
}

module communication 'modules/communication.bicep' = {
  name: 'Deploy-Communication-Service'
  params: {
    communicationServiceName: 'av-comms-${resourceToken}'
    identityName: identityName
    dataLocation: 'United States'
    workspaceName: workspaceName
  }
  dependsOn: [
    identity
    appinsights
  ]
}

module webpubsub 'modules/webpubsub.bicep' = {
  name: 'Deploy-Web-PubSub'
  params: {
    webPubSubName: 'av-wps-${resourceToken}'
    location: location
    identityName: identityName
  }
  dependsOn: [
    identity
  ]
}

module aifoundry 'modules/aiservices.bicep' = {
  name: 'Deploy-AI-Foundry'
  params: {
    name: foundryname
    location: foundryLocation
    identityName: identityName
    customSubDomainName: foundryname
    restoreOpenAi: restoreOpenAi
    chatGptModelName: chatGptModelName
    chatGptDeploymentName: chatGptDeploymentName
    chatGptDeploymentVersion: chatGptDeploymentVersion
    chatGptDeploymentCapacity: chatGptDeploymentCapacity
    chatGptSkuName: chatGptSkuName
    embeddingModelName: embeddingModelName
    embeddingDeploymentName: embeddingDeploymentName
    embeddingDeploymentVersion: embeddingDeploymentVersion
    embeddingDeploymentCapacity: embeddingDeploymentCapacity
    embeddingSkuName: embeddingSkuName
    imageModelName: imageModelName
    imageDeploymentName: imageDeploymentName
    imageDeploymentVersion: imageDeploymentVersion
    imageDeploymentCapacity: imageDeploymentCapacity
    imageSkuName: imageSkuName
    imageModelFormat: imageModelFormat
    modelRouterDeploymentVersion: modelRouterDeploymentVersion
    modelRouterSkuName: empty(modelRouterSkuName) ? 'GlobalStandard' : modelRouterSkuName
    decisionDeploymentVersion: decisionDeploymentVersion
    decisionSkuName: empty(decisionSkuName) ? 'GlobalStandard' : decisionSkuName
    kind: AIServicesKind
    publicNetworkAccess: publicNetworkAccess
    aadAdminObjectId: aadAdminObjectId
    deployerPrincipalType: deployerPrincipalType
    projectName: 'av-aiproject-${resourceToken}'
    appInsightsId: appinsights.outputs.resourceId
    appInsightConnectionString: appinsights.outputs.connectionString
    appInsightConnectionName: 'AppInsights'
    aoaiConnectionName: 'av-aoai-connection-${resourceToken}'
    storageAccountName: storage.outputs.storageAccountName
    storageAccountConnectionName: 'av-storage-connection-${resourceToken}'
    skipLocalDevRoleAssignments: skipLocalDevRoleAssignments
  }
}

module database 'modules/database.bicep' = {
  name: 'Deploy-Database'
  params: {
    sqlServerName: sqlServerName
    location: location
    identityName: identityName
    seedIdentityName: seedIdentity.name
    useFreeLimit: useFreeLimit
    sqlDatabaseName: sqlDatabaseName
  }
  dependsOn: [
    identity
  ]
}

module sqlPrivateNetwork 'modules/sql-private-network.bicep' = {
  name: 'Deploy-SQL-Private-Network'
  params: {
    virtualNetworkName: 'av-vnet-${resourceToken}'
    location: location
    sqlServerName: sqlServerName
  }
  dependsOn: [
    database
  ]
}

module sqlChangesEventHub 'modules/eventhubs.bicep' = {
  name: 'Deploy-SQL-Changes-Event-Hub'
  params: {
    namespaceName: 'av-evh-${resourceToken}'
    location: location
    identityName: identityName
  }
  dependsOn: [
    identity
  ]
}

module acr 'modules/acr.bicep' = {
  name: 'Deploy-ACR'
  params: {
    acrName: acrName
    workspaceName: workspaceName
    adminUserEnabled: adminUserEnabled
    diagnosticsName: diagnosticsName
    location: location
  }
}

// Surface ACR endpoint for azd environment injection
output AZURE_CONTAINER_REGISTRY_ENDPOINT string = acr.outputs.loginServer

module appinsights 'modules/applicationinsights.bicep' = {
  name: 'Deploy-Application-Insights'
  params: {
    appName: appInsightsName
    workspaceName: workspaceName
    location: location
    identityName: identityName
    aadAdminObjectId: aadAdminObjectId
    deployerPrincipalType: deployerPrincipalType
    skipLocalDevRoleAssignments: skipLocalDevRoleAssignments
  }
  dependsOn: [
    identity
  ]
}

module containerApp 'modules/aca.bicep' = {
  name: 'Deploy-Container-App-Environment'
  params: {
    location: location
    appInsightsName:appInsightsName
    containerAppEnvName:'av-env-${resourceToken}'
    workspaceName:workspaceName
    containerRegistryName:acrName
    identityName:identityName
    storageAccountName:storage.outputs.storageAccountName
    infrastructureSubnetId: sqlPrivateNetwork.outputs.containerAppsSubnetId
  }
  dependsOn: [
    appinsights
    acr
  ]
}

// Canonical api-mcp public base URL / OAuth issuer, derived from the deployed Container Apps
// environment domain (matches aca-api-mcp.bicep's own MCP_PUBLIC_BASE_URL derivation). The DAB
// resource server reuses this issuer and the {issuer}/dab audience — no hard-coded hostnames.
var mcpPublicBaseUrl = 'https://av-mcp-${resourceToken}.${containerApp.outputs.containerAppEnvDefaultDomain}'

module containerAppApi 'modules/aca-api.bicep' = {
  name: 'Deploy-Container-App-API'
  params: {
    location: location
    appInsightsName:appInsightsName
    apiName:'av-api-${resourceToken}'
    containerRegistryName:acrName
    identityName:identityName
    sqlConnectionString: database.outputs.connectionString
    revisionSuffix:revisionSuffix
    containerAppEnvId: containerApp.outputs.containerAppEnvId
    minReplica:0
    maxReplica:3
    // DAB validates api-mcp-issued bearer tokens against the shared OAuth issuer and the
    // dedicated DAB audience ({issuer}/dab). Both are derived from the deployed api-mcp FQDN
    // (same value api-mcp advertises as MCP_PUBLIC_BASE_URL); no hard-coded hostnames.
    dabJwtIssuer: mcpPublicBaseUrl
    dabJwtAudience: '${mcpPublicBaseUrl}/dab'
  }
}

module containerAppApiMcp 'modules/aca-api-mcp.bicep' = {
  name: 'Deploy-Container-App-API-MCP'
  params: {
    location: location
    appInsightsName: appInsightsName
    apiMcpName: 'av-mcp-${resourceToken}'
    containerRegistryName: acrName
    identityName: identityName
    storageAccountName: storage.outputs.storageAccountName
    sqlConnectionString: database.outputs.connectionString
    aiFoundryEndpoint: aifoundry.outputs.endpoint
    apiFunctionsUrl: apiFunctions.outputs.apiFunctionsUrl
    minReplica: 0
    maxReplica: 1
    revisionSuffix: revisionSuffix
    containerAppEnvId: containerApp.outputs.containerAppEnvId
    containerAppEnvDefaultDomain: containerApp.outputs.containerAppEnvDefaultDomain
    keyVaultUri: keyvault.outputs.keyVaultUri
    signingCertificateName: 'mcp-signing'
  }
}

module apiFunctions 'modules/flex-api-functions.bicep' = {
  name: 'Deploy-Flex-API-Functions'
  params: {
    location: location
    appInsightsName: appInsightsName
    apiFunctionsName: 'av-func-${resourceToken}'
    identityName: identityName
    sqlConnectionString: database.outputs.connectionString
    aiFoundryEndpoint: aifoundry.outputs.endpoint
    chatGptDeploymentName: chatGptDeploymentName
    imageDeploymentName: aifoundry.outputs.imageDeploymentName
    decisionDeploymentName: aifoundry.outputs.decisionDeploymentName
    sqlChangesEventHubNamespace: sqlChangesEventHub.outputs.namespaceName
    sqlChangesEventHubName: sqlChangesEventHub.outputs.eventHubName
    sqlChangesConsumerGroup: sqlChangesEventHub.outputs.consumerGroupName
    storageAccountName: storage.outputs.storageAccountName
    communicationServiceEndpoint: communication.outputs.communicationServiceEndpoint
    emailSenderDomain: communication.outputs.senderDomain
    foundryProjectEndpoint: aifoundry.outputs.projectEndpoint
    webPubSubHostName: webpubsub.outputs.webPubSubHostName
    monitoringWorkspaceId: appinsights.outputs.workspaceCustomerId
    monitoringMetricResources: monitoringMetricResources
    monitoringWorkbookUrl: monitoringWorkbookUrl
    monitoringGrafanaUrl: monitoringGrafanaUrl
    monitoringApplicationInsightsUrl: monitoringApplicationInsightsUrl
    // The Functions resource server validates api-mcp-issued bearer tokens against the shared
    // OAuth issuer and the dedicated Functions audience ({issuer}/functions). Both are derived
    // from the deployed api-mcp FQDN (same value api-mcp advertises as MCP_PUBLIC_BASE_URL); no
    // hard-coded hostnames. Enforced: all three first-party apps attach per-user Functions
    // tokens and api-mcp attaches a self-minted service token to its proxied calls.
    functionsJwtIssuer: mcpPublicBaseUrl
    functionsJwtAudience: '${mcpPublicBaseUrl}/functions'
    functionsOAuthMode: 'enforced'
    virtualNetworkSubnetId: sqlPrivateNetwork.outputs.functionsSubnetId
  }
}

module monitoringAccess 'modules/monitoring-access.bicep' = {
    name: 'Deploy-Monitoring-Access'
    params: {
      identityPrincipalId: identity.outputs.principalId
      sqlServerName: sqlServerName
      sqlDatabaseName: sqlDatabaseName
      storageAccountName: storage.outputs.storageAccountName
      functionsName: 'av-func-${resourceToken}'
      dabName: 'av-api-${resourceToken}'
      mcpName: 'av-mcp-${resourceToken}'
      webPubSubName: 'av-wps-${resourceToken}'
      foundryName: foundryname
      keyVaultName: keyVaultName
    }
    dependsOn: [apiFunctions, containerAppApi, containerAppApiMcp, keyvault]
  }

module monitoringViews 'modules/monitoring.bicep' = {
    name: 'Deploy-Monitoring-Views'
    params: {
      location: location
      resourceToken: resourceToken
      workspaceResourceId: appinsights.outputs.workspaceResourceId
      webPubSubResourceId: resourceId('Microsoft.SignalRService/webPubSub', 'av-wps-${resourceToken}')
      metricResources: monitoringMetricResources
      enableGrafana: enableMonitoringGrafana
      actionGroupId: monitoringActionGroupId
    }
    dependsOn: [webpubsub]
  }

module healthModel 'modules/healthmodel.bicep' = if (enableHealthModel) {
  name: 'Deploy-Health-Model'
  params: {
    location: location
    resourceToken: resourceToken
    workspaceResourceId: appinsights.outputs.workspaceResourceId
    sqlServerName: sqlServerName
    sqlDatabaseName: sqlDatabaseName
    storageAccountName: storage.outputs.storageAccountName
    keyVaultName: keyVaultName
    foundryName: foundryname
  }
  dependsOn: [apiFunctions, containerAppApi, containerAppApiMcp, containerAppAdmin, containerAppManufacturing, staticWebAppFrontend, webpubsub, keyvault, database]
}

module containerAppSeedJob 'modules/aca-seed-job.bicep' = {
  name: 'Deploy-Container-App-Seed-Job'
  params: {
    location: location
    appInsightsName: appInsightsName
    seedJobName: 'av-seed-job-${resourceToken}'
    containerRegistryName: acrName
    identityName: identityName
    seedIdentityName: seedIdentity.name
    sqlServerName: sqlServerName
    sqlDatabaseName: sqlDatabaseName
    sqlChangesEventHubNamespace: sqlChangesEventHub.outputs.namespaceName
    sqlChangesEventHubName: sqlChangesEventHub.outputs.eventHubName
    containerAppEnvId: containerApp.outputs.containerAppEnvId
    // imageName omitted - will use bootstrap image during initial provision
    // and get updated with actual image during azd deploy
  }
  dependsOn: [
    database
    acr
    appinsights
  ]
}

module staticWebAppFrontend 'modules/swa-app.bicep' = {
  name: 'Deploy-Static-Web-App-Frontend'
  params: {
    swaName: 'av-app-${resourceToken}'
    location: staticWebAppLocation
    identityName: identityName
    apiUrl: containerAppApi.outputs.apiUrl
    apiFunctionsUrl: apiFunctions.outputs.apiFunctionsUrl
    apiMcpUrl: containerAppApiMcp.outputs.apiMcpUrl
    appInsightsConnectionString: appinsights.outputs.connectionString
    webPubSubHostName: webpubsub.outputs.webPubSubHostName
  }
}

module containerAppMcpInspector 'modules/aca-mcp-inspector.bicep' = {
  name: 'Deploy-Container-App-MCP-Inspector'
  params: {
    location: location
    appInsightsName: appInsightsName
    mcpInspectorName: 'av-mcp-inspector-${resourceToken}'
    containerRegistryName: acrName
    identityName: identityName
    apiMcpUrl: containerAppApiMcp.outputs.apiMcpUrl
    apiDabMcpUrl: 'https://${containerAppApi.outputs.apiFqdn}/mcp'
    containerAppEnvId: containerApp.outputs.containerAppEnvId
    containerAppEnvDefaultDomain: containerApp.outputs.containerAppEnvDefaultDomain
    minReplica: 0
    maxReplica: 1
    revisionSuffix: revisionSuffix
  }
}

module containerAppAdmin 'modules/aca-app-admin.bicep' = {
  name: 'Deploy-Container-App-Admin'
  params: {
    location: location
    appAdminName: 'av-app-admin-${resourceToken}'
    containerRegistryName: acrName
    identityName: identityName
    apiUrl: containerAppApi.outputs.apiUrl
    apiFunctionsUrl: apiFunctions.outputs.apiFunctionsUrl
    apiMcpUrl: containerAppApiMcp.outputs.apiMcpUrl
    appInsightsConnectionString: appinsights.outputs.connectionString
    appUrl: staticWebAppFrontend.outputs.appRedirectUri
    mcpInspectorUrl: containerAppMcpInspector.outputs.mcpInspectorUrl
    appManufacturingUrl: containerAppManufacturing.outputs.appManufacturingUrl
    webPubSubHostName: webpubsub.outputs.webPubSubHostName
    minReplica: 0
    maxReplica: 3
    revisionSuffix: revisionSuffix
    containerAppEnvId: containerApp.outputs.containerAppEnvId
  }
}

module containerAppManufacturing 'modules/aca-app-manufacturing.bicep' = {
  name: 'Deploy-Container-App-Manufacturing'
  params: {
    location: location
    appManufacturingName: 'av-app-manufactur-${resourceToken}'
    containerRegistryName: acrName
    identityName: identityName
    apiUrl: containerAppApi.outputs.apiUrl
    apiFunctionsUrl: apiFunctions.outputs.apiFunctionsUrl
    apiMcpUrl: containerAppApiMcp.outputs.apiMcpUrl
    appInsightsConnectionString: appinsights.outputs.connectionString
    webPubSubHostName: webpubsub.outputs.webPubSubHostName
    minReplica: 0
    maxReplica: 3
    revisionSuffix: revisionSuffix
    containerAppEnvId: containerApp.outputs.containerAppEnvId
  }
}

output APP_URL string = staticWebAppFrontend.outputs.appRedirectUri
output MONITORING_WORKSPACE_ID string = appinsights.outputs.workspaceCustomerId
output MONITORING_WORKSPACE_RESOURCE_ID string = appinsights.outputs.workspaceResourceId
output APPLICATIONINSIGHTS_RESOURCE_ID string = appinsights.outputs.resourceId
output MONITORING_WORKBOOK_URL string = monitoringWorkbookUrl
output MONITORING_GRAFANA_URL string = monitoringGrafanaUrl
output APP_REDIRECT_URI string = staticWebAppFrontend.outputs.appRedirectUri
output APP_ADMIN_URL string = containerAppAdmin.outputs.appAdminUrl
output APP_MANUFACTURING_URL string = containerAppManufacturing.outputs.appManufacturingUrl

// Expose values needed for local debugging / .env population
output APPLICATIONINSIGHTS_CONNECTION_STRING string = containerApp.outputs.applicationInsightsConnectionString
output APPINSIGHTS_INSTRUMENTATIONKEY string = appinsights.outputs.instrumentationKey
output APPINSIGHTS_CONNECTIONSTRING string = appinsights.outputs.connectionString

// API URL (DAB GraphQL endpoint) from the API Container App module
output API_URL string = containerAppApi.outputs.apiUrl

// Azure Client Id of the user-assigned managed identity
output AZURE_CLIENT_ID string = identity.outputs.clientId

output USER_MANAGED_IDENTITY_NAME string = identityName

output SEED_MANAGED_IDENTITY_NAME string = seedIdentity.name
output SEED_MANAGED_IDENTITY_CLIENT_ID string = seedIdentity.properties.clientId
output SEED_MANAGED_IDENTITY_PRINCIPAL_ID string = seedIdentity.properties.principalId

output SQL_SERVER_NAME string = sqlServerName

output STORAGE_ACCOUNT_NAME string = storage.outputs.storageAccountName

// Service names for azd deploy mapping (required by azd CLI)
output SERVICE_APP_NAME string = staticWebAppFrontend.outputs.staticWebAppName
output SERVICE_APP_ADMIN_NAME string = containerAppAdmin.outputs.appAdminName
output SERVICE_APP_MANUFACTURING_NAME string = containerAppManufacturing.outputs.appManufacturingName
output SERVICE_API_NAME string = 'av-api-${resourceToken}'
output SERVICE_API_FUNCTIONS_NAME string = 'av-func-${resourceToken}'
output SERVICE_API_MCP_NAME string = 'av-mcp-${resourceToken}'
output SERVICE_SEED_JOB_NAME string = containerAppSeedJob.outputs.seedJobName
output SERVICE_MCP_INSPECTOR_NAME string = containerAppMcpInspector.outputs.mcpInspectorName

output API_FUNCTIONS_URL string = apiFunctions.outputs.apiFunctionsUrl
output MCP_SERVICE_URL string = containerAppApiMcp.outputs.apiMcpUrl
output API_MCP_URL string = containerAppApiMcp.outputs.apiMcpUrl
output MCP_INSPECTOR_URL string = containerAppMcpInspector.outputs.mcpInspectorUrl
output MCP_INSPECTOR_APP_URL string = containerAppMcpInspector.outputs.mcpInspectorUrl

// MCP OAuth signing (Key Vault). The postprovision hook creates the RSA signing
// certificate here and the postdeploy hook wires OAuth redirect URIs.
output MCP_SIGNING_KEY_VAULT_NAME string = keyvault.outputs.keyVaultName
output MCP_SIGNING_KEY_VAULT_URI string = keyvault.outputs.keyVaultUri
output MCP_SIGNING_CERTIFICATE_NAME string = 'mcp-signing'

// Static Web App deployment token for azd deploy
@secure()
output AZURE_STATIC_WEB_APP_DEPLOYMENT_TOKEN string = staticWebAppFrontend.outputs.deploymentToken

// Communication Services outputs
output COMMUNICATION_SERVICE_NAME string = communication.outputs.communicationServiceName
output COMMUNICATION_SERVICE_ENDPOINT string = communication.outputs.communicationServiceEndpoint
output EMAIL_SENDER_DOMAIN string = communication.outputs.senderDomain
output PROJECT_NAME string = aifoundry.outputs.projectName
output PROJECT_RESOURCE_ID string = aifoundry.outputs.projectResourceId
output AZURE_AI_PROJECT_ID string = aifoundry.outputs.projectResourceId
output AI_FOUNDRY_PROJECT_ENDPOINT string = aifoundry.outputs.projectEndpoint
output FOUNDRY_PROJECT_ENDPOINT string = aifoundry.outputs.projectEndpoint
output chatGptDeploymentName string = chatGptDeploymentName
// Empty when preup found no quota; agent scripts fall back to the chat deployment.
output MODEL_ROUTER_DEPLOYMENT string = aifoundry.outputs.modelRouterDeploymentName
output DECISION_DEPLOYMENT string = aifoundry.outputs.decisionDeploymentName

// SQL Change Event Streaming → Event Hubs → Functions DatabaseChanges
output EVENT_HUB_NAMESPACE string = sqlChangesEventHub.outputs.namespaceName
output EVENT_HUB_NAME string = sqlChangesEventHub.outputs.eventHubName
output CONTAINER_APP_ENVIRONMENT_NAME string = containerApp.outputs.containerAppEnvName

// Web PubSub outputs (real-time push notifications)
output WEB_PUBSUB_HOST_NAME string = webpubsub.outputs.webPubSubHostName

output HEALTH_MODEL_NAME string = enableHealthModel ? healthModel!.outputs.healthModelName : ''
