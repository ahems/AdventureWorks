param appInsightsName string = 'av-appinsights-${toLower(uniqueString(resourceGroup().id))}'
param apiFunctionsName string = 'av-func-${uniqueString(resourceGroup().id)}'
param location string = resourceGroup().location
param identityName string = 'av-identity-${uniqueString(resourceGroup().id)}'
@secure()
param sqlConnectionString string
param aiFoundryEndpoint string = ''
param chatGptDeploymentName string = ''
// Foundry image deployment name (aiservices.bicep output); empty when no image model was deployed.
param imageDeploymentName string = ''
// gpt-6-luna deployment for the Azure OpenAI Decisions API; empty disables Decision gates (callers keep current behaviour).
param decisionDeploymentName string = ''
// SQL Change Event Streaming destination consumed by the DatabaseChanges Event Hubs trigger.
param sqlChangesEventHubNamespace string
param sqlChangesEventHubName string
param sqlChangesConsumerGroup string
param storageAccountName string = ''
param communicationServiceEndpoint string = ''
param emailSenderDomain string = ''
param foundryProjectEndpoint string = ''
param simulationTimeScaleFactor string = '60'
param simulationScrapRate string = '0.05'
param materialsRetryDelaySeconds string = '30'
param agentTranslationId string = ''
param agentReviewBatchId string = ''
param agentReviewAnalysisId string = ''
param agentEmailContentId string = ''
param agentCatalogSuggestionId string = ''
param agentManufacturingContentId string = 'manufacturing-content-agent'
param webPubSubHostName string = ''
param monitoringWorkspaceId string = ''
param monitoringMetricResources array = []
param monitoringWorkbookUrl string = ''
param monitoringGrafanaUrl string = ''
param monitoringApplicationInsightsUrl string = ''
// api-mcp OAuth issuer + dedicated Functions audience used by the Functions resource server
// to validate bearer tokens (api-functions/Auth reads FUNCTIONS_JWT_ISSUER / FUNCTIONS_JWT_AUDIENCE).
// Derived from the deployed api-mcp FQDN in main.bicep; no hard-coded hostnames. When empty (e.g. a
// standalone deploy) the resource server cannot resolve metadata and stays in passthrough mode.
param functionsJwtIssuer string = ''
param functionsJwtAudience string = ''
// Enforcement mode for the Functions OAuth middleware (audit | enforced). main.bicep passes
// 'enforced'; only explicit Public-tier routes are reachable without a token in that mode.
@allowed([
  'disabled'
  'audit'
  'enforced'
])
param functionsOAuthMode string = 'enforced'
param virtualNetworkSubnetId string

resource azidentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: identityName
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

resource flexPlan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: '${apiFunctionsName}-plan'
  location: location
  kind: 'functionapp'
  sku: {
    tier: 'FlexConsumption'
    name: 'FC1'
  }
  properties: {
    reserved: true // Required for Linux
  }
}

// TLS 1.3 minimum for the app and SCM endpoints. TLS 1.3 clients also negotiate the App Service
// front end's hybrid post-quantum key exchange (X25519MLKEM768) automatically.
var transportSecurityConfig = {
  minTlsVersion: '1.3'
  scmMinTlsVersion: '1.3'
  ftpsState: 'Disabled'
  http20Enabled: true
}

resource functionApp 'Microsoft.Web/sites@2023-12-01' = {
  name: apiFunctionsName
  location: location
  kind: 'functionapp,linux'
  tags: {
    'azd-service-name': 'api-functions'
  }
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${azidentity.id}': {}
    }
  }
  properties: {
    serverFarmId: flexPlan.id
    httpsOnly: true
    virtualNetworkSubnetId: virtualNetworkSubnetId
    functionAppConfig: {
      deployment: {
        storage: {
          type: 'blobContainer'
          value: 'https://${storageAccountName}.blob.${environment().suffixes.storage}/function-releases'
          authentication: {
            type: 'UserAssignedIdentity'
            userAssignedIdentityResourceId: azidentity.id
          }
        }
      }
      scaleAndConcurrency: {
        maximumInstanceCount: 5
        // No always-ready instances: order processing arrives through the DatabaseChanges
        // Event Hubs trigger, which scales from zero, so idle cost (and SQL auto-pause) is preserved.
        instanceMemoryMB: 2048
      }
      runtime: {
        name: 'dotnet-isolated'
        version: '10.0'
      }
    }
    siteConfig: {
      minTlsVersion: transportSecurityConfig.minTlsVersion
      scmMinTlsVersion: transportSecurityConfig.scmMinTlsVersion
      ftpsState: transportSecurityConfig.ftpsState
      http20Enabled: transportSecurityConfig.http20Enabled
      appSettings: [
        {
          name: 'MONITORING_WORKSPACE_ID'
          value: monitoringWorkspaceId
        }
        {
          name: 'MONITORING_METRIC_RESOURCES'
          value: string(monitoringMetricResources)
        }
        {
          name: 'MONITORING_LINK_WORKBOOK'
          value: monitoringWorkbookUrl
        }
        {
          name: 'MONITORING_LINK_GRAFANA'
          value: monitoringGrafanaUrl
        }
        {
          name: 'MONITORING_LINK_APPLICATIONINSIGHTS'
          value: monitoringApplicationInsightsUrl
        }
        {
          name: 'SQL_CONNECTION_STRING'
          value: sqlConnectionString
        }
        {
          name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
          value: appInsights.properties.ConnectionString
        }
        {
          name: 'AZURE_CLIENT_ID'
          value: azidentity.properties.clientId
        }
        {
          name: 'AZURE_OPENAI_ENDPOINT'
          value: aiFoundryEndpoint
        }
        {
          name: 'chatGptDeploymentName'
          value: chatGptDeploymentName
        }
        {
          name: 'AI_IMAGE_DEPLOYMENT_NAME'
          value: imageDeploymentName
        }
        {
          name: 'DECISION_DEPLOYMENT'
          value: decisionDeploymentName
        }
        // Identity-based Event Hubs connection for the SQL Change Event Streaming consumer.
        {
          name: 'EventHubConnection__fullyQualifiedNamespace'
          value: '${sqlChangesEventHubNamespace}.servicebus.windows.net'
        }
        {
          name: 'EventHubConnection__credential'
          value: 'managedidentity'
        }
        {
          name: 'EventHubConnection__clientId'
          value: azidentity.properties.clientId
        }
        {
          name: 'SQL_CHANGES_EVENT_HUB'
          value: sqlChangesEventHubName
        }
        {
          name: 'SQL_CHANGES_CONSUMER_GROUP'
          value: sqlChangesConsumerGroup
        }
        // Anonymous storefront AI routes: per-client fixed window + global daily budget (aiRateLimits table).
        {
          name: 'AI_RATE_LIMIT_WINDOW_SECONDS'
          value: '300'
        }
        {
          name: 'AI_RATE_LIMIT_HELPME_PER_WINDOW'
          value: '20'
        }
        {
          name: 'AI_RATE_LIMIT_SEARCH_PER_WINDOW'
          value: '60'
        }
        {
          name: 'AI_RATE_LIMIT_HELPME_DAILY_BUDGET'
          value: '1000'
        }
        {
          name: 'AI_RATE_LIMIT_SEARCH_DAILY_BUDGET'
          value: '5000'
        }
        {
          name: 'AI_RATE_LIMIT_HASH_SALT'
          value: uniqueString(subscription().id, resourceGroup().id, apiFunctionsName, 'ai-rate-limit')
        }
        {
          name: 'EMBEDDING_GENERATION_ENDPOINT'
          value: 'https://${apiFunctionsName}.azurewebsites.net/api/GenerateProductReviewEmbeddings_HttpStart'
        }
        {
          name: 'AzureWebJobsStorage__accountName'
          value: storageAccountName
        }
        {
          name: 'AzureWebJobsStorage__credential'
          value: 'managedidentity'
        }
        {
          name: 'AzureWebJobsStorage__clientId'
          value: azidentity.properties.clientId
        }
        {
          name: 'AzureWebJobsStorage__blobServiceUri'
          value: 'https://${storageAccountName}.blob.${environment().suffixes.storage}'
        }
        {
          name: 'AzureWebJobsStorage__queueServiceUri'
          value: 'https://${storageAccountName}.queue.${environment().suffixes.storage}'
        }
        {
          name: 'AzureWebJobsStorage__tableServiceUri'
          value: 'https://${storageAccountName}.table.${environment().suffixes.storage}'
        }
        {
          name: 'COMMUNICATION_SERVICE_ENDPOINT'
          value: communicationServiceEndpoint
        }
        {
          name: 'EMAIL_SENDER_DOMAIN'
          value: emailSenderDomain
        }
        {
          name: 'AI_FOUNDRY_PROJECT_ENDPOINT'
          value: foundryProjectEndpoint
        }
        {
          name: 'SIMULATION_TIME_SCALE_FACTOR'
          value: simulationTimeScaleFactor
        }
        {
          name: 'SIMULATION_SCRAP_RATE'
          value: simulationScrapRate
        }
        {
          name: 'MATERIALS_RETRY_DELAY_SECONDS'
          value: materialsRetryDelaySeconds
        }
        {
          name: 'AI_AGENT_TRANSLATION_ID'
          value: agentTranslationId
        }
        {
          name: 'AI_AGENT_REVIEW_BATCH_ID'
          value: agentReviewBatchId
        }
        {
          name: 'AI_AGENT_REVIEW_ANALYSIS_ID'
          value: agentReviewAnalysisId
        }
        {
          name: 'AI_AGENT_EMAIL_CONTENT_ID'
          value: agentEmailContentId
        }
        {
          name: 'AI_AGENT_CATALOG_SUGGESTION_ID'
          value: agentCatalogSuggestionId
        }
        {
          name: 'AI_AGENT_MANUFACTURING_CONTENT_ID'
          value: agentManufacturingContentId
        }
        {
          // Self-referencing URL so the queue trigger can POST step callbacks
          // back to the Functions API without needing an external env var.
          name: 'API_FUNCTIONS_URL'
          value: 'https://${apiFunctionsName}.azurewebsites.net'
        }
        {
          name: 'WEB_PUBSUB_HOST_NAME'
          value: webPubSubHostName
        }
        {
          name: 'FUNCTIONS_JWT_ISSUER'
          value: functionsJwtIssuer
        }
        {
          name: 'FUNCTIONS_JWT_AUDIENCE'
          value: functionsJwtAudience
        }
        {
          name: 'FUNCTIONS_OAUTH_MODE'
          value: functionsOAuthMode
        }
      ]
    }
  }
}

resource functionAppCors 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: functionApp
  name: 'web'
  // Repeat the transport settings: this config/web PUT must not revert them to platform defaults.
  properties: {
    minTlsVersion: transportSecurityConfig.minTlsVersion
    scmMinTlsVersion: transportSecurityConfig.scmMinTlsVersion
    ftpsState: transportSecurityConfig.ftpsState
    http20Enabled: transportSecurityConfig.http20Enabled
    cors: {
      allowedOrigins: ['*']
    }
  }
}

output apiFunctionsUrl string = 'https://${functionApp.properties.defaultHostName}'
output apiFunctionsFqdn string = functionApp.properties.defaultHostName
output apiFunctionsName string = functionApp.name
