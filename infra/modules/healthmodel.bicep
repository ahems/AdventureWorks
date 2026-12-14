// Azure Monitor health model: three user journeys (storefront, admin, manufacturing) rolled up
// from the platform services they depend on. Every non-Resource-Health signal is billed per
// month (log signals by refresh frequency), so signals are deliberately few: free Resource
// Health everywhere, cheap platform metrics, and App Insights log signals refreshed every 15
// minutes (the cheapest log tier). Traffic-based signals report 0 when idle, so scale-to-zero
// services are not "unhealthy", and no synthetic availability tests wake them up.
param location string
param resourceToken string
param workspaceResourceId string
param sqlServerName string
param sqlDatabaseName string
param storageAccountName string
param keyVaultName string
param foundryName string
param eventHubNamespaceName string
@description('Optional action group notified when a user journey becomes unhealthy.')
param actionGroupId string = ''

// Microsoft.CloudHealth/healthmodels is offered in a limited region set; fall back like Grafana.
var supportedLocations = [
  'uksouth', 'centralus', 'canadacentral', 'swedencentral', 'southeastasia', 'switzerlandnorth', 'italynorth'
  'northeurope', 'germanywestcentral', 'australiaeast', 'eastasia', 'japanwest', 'westus3', 'westeurope'
]
var modelLocation = contains(supportedLocations, toLower(replace(location, ' ', ''))) ? location : 'swedencentral'

var authSettingName = 'system-identity'
var monitoringReaderRole = '43d0d8ad-25c7-4714-9337-8ba259a9fe05'
var dabHost = 'av-api-${resourceToken}'
// HTTP requests are recorded by the Flex Consumption host under the site name; the worker's
// 'api-functions' role only carries queue/timer processing.
var functionsHostRole = 'av-func-${resourceToken}'
var logRefresh = 'PT15M'

var ids = {
  storefront: resourceId('Microsoft.Web/staticSites', 'av-app-${resourceToken}')
  admin: resourceId('Microsoft.App/containerApps', 'av-app-admin-${resourceToken}')
  manufacturing: resourceId('Microsoft.App/containerApps', 'av-app-manufactur-${resourceToken}')
  functions: resourceId('Microsoft.Web/sites', 'av-func-${resourceToken}')
  dab: resourceId('Microsoft.App/containerApps', 'av-api-${resourceToken}')
  mcp: resourceId('Microsoft.App/containerApps', 'av-mcp-${resourceToken}')
  sql: resourceId('Microsoft.Sql/servers/databases', sqlServerName, sqlDatabaseName)
  storage: resourceId('Microsoft.Storage/storageAccounts', storageAccountName)
  webpubsub: resourceId('Microsoft.SignalRService/webPubSub', 'av-wps-${resourceToken}')
  keyvault: resourceId('Microsoft.KeyVault/vaults', keyVaultName)
  foundry: resourceId('Microsoft.CognitiveServices/accounts', foundryName)
  eventhubs: resourceId('Microsoft.EventHub/namespaces', eventHubNamespaceName)
}

// Percentage of failed (5xx) HTTP requests over the signal window; 0 when idle.
func failureRatioQuery(filter string) string => 'AppRequests | where ${filter} and isempty(tostring(Properties["messaging.operation.type"])) | summarize total = count(), failed = countif(toint(ResultCode) >= 500) | extend failurePercent = iff(total == 0, 0.0, 100.0 * failed / total) | project failurePercent'

// Share of a browser app's API calls that failed on the network, timed out or returned 5xx,
// using the app's own outcome events so aborted queries and auth denials don't count. Fewer
// than five calls in the window reports 0, so one failed call from an idle demo isn't an outage.
func browserFailureQuery(role string) string => 'let calls = toscalar(AppDependencies | where AppRoleName == "${role}" and ClientType == "Browser" | count); let failed = toscalar(AppEvents | where AppRoleName == "${role}" and Name == "browser.http-outcome" and tostring(Properties["outcome"]) in ("network-failure", "upstream-failure", "timeout") | count); print failurePercent = iff(calls < 5, 0.0, min_of(100.0, 100.0 * failed / calls))'

func resourceSignals(resourceId string, signals array) object => {
  authenticationSetting: 'system-identity'
  azureResourceId: resourceId
  resourceHealth: { enabled: 'Enabled' }
  signals: signals
}

func resourceHealthOnly(resourceId string) object => resourceSignals(resourceId, [])

func countMetric(name string, displayName string, metricNamespace string, metricName string, aggregationType string, timeGrain string, degraded int, unhealthy int) object => {
  name: name
  displayName: displayName
  signalKind: 'AzureResourceMetric'
  metricNamespace: metricNamespace
  metricName: metricName
  aggregationType: aggregationType
  timeGrain: timeGrain
  refreshInterval: 'PT5M'
  dataUnit: 'Count'
  evaluationRules: {
    degradedRule: { operator: 'GreaterThanOrEqual', threshold: degraded }
    unhealthyRule: { operator: 'GreaterThanOrEqual', threshold: unhealthy }
  }
}

// Crash, OOM or failed-probe restarts; no data (Unknown) while the app is scaled to zero.
func replicaRestarts() object => countMetric('replica-restarts', 'Replica restarts', 'Microsoft.App/containerApps', 'RestartCount', 'Maximum', 'PT15M', 1, 3)

func browserFailureSignal(role string) object => {
  name: 'browser-api-failures'
  displayName: 'Browser API call failures'
  signalKind: 'LogAnalyticsQuery'
  queryText: browserFailureQuery(role)
  valueColumnName: 'failurePercent'
  timeGrain: 'PT15M'
  refreshInterval: 'PT15M'
  dataUnit: 'Percent'
  evaluationRules: {
    degradedRule: { operator: 'GreaterThan', threshold: 5 }
    unhealthyRule: { operator: 'GreaterThan', threshold: 20 }
  }
}

func logSignals(workspaceId string, signals array) object => {
  authenticationSetting: 'system-identity'
  logAnalyticsWorkspaceResourceId: workspaceId
  signals: signals
}

var failureRatioRules = {
  degradedRule: { operator: 'GreaterThan', threshold: 5 }
  unhealthyRule: { operator: 'GreaterThan', threshold: 20 }
}

var worstOf = { aggregationType: 'WorstOf' }

var platformEntities = [
  {
    name: 'storefront-swa'
    displayName: 'Storefront Static Web App'
    impact: 'Standard'
    signalGroups: {
      // Static Web App metrics support only PT5M, PT1H and P1D time grains.
      azureResource: resourceSignals(ids.storefront, [
        countMetric('site-errors', 'Site errors', 'Microsoft.Web/staticSites', 'SiteErrors', 'Total', 'PT5M', 3, 10)
      ])
      azureLogAnalytics: logSignals(workspaceResourceId, [browserFailureSignal('app-eshop')])
    }
  }
  {
    name: 'admin-app'
    displayName: 'Admin Container App'
    impact: 'Standard'
    signalGroups: {
      azureResource: resourceSignals(ids.admin, [replicaRestarts()])
      azureLogAnalytics: logSignals(workspaceResourceId, [browserFailureSignal('app-admin')])
    }
  }
  {
    name: 'manufacturing-app'
    displayName: 'Manufacturing Container App'
    impact: 'Standard'
    signalGroups: {
      azureResource: resourceSignals(ids.manufacturing, [replicaRestarts()])
      azureLogAnalytics: logSignals(workspaceResourceId, [browserFailureSignal('app-manufacturing')])
    }
  }
  {
    name: 'functions'
    displayName: 'Azure Functions API'
    impact: 'Standard'
    signalGroups: {
      azureResource: resourceHealthOnly(ids.functions)
      azureLogAnalytics: logSignals(workspaceResourceId, [
        {
          name: 'functions-5xx-ratio'
          displayName: 'HTTP 5xx ratio'
          signalKind: 'LogAnalyticsQuery'
          queryText: failureRatioQuery('AppRoleName == "${functionsHostRole}" and Url has "/api/"')
          valueColumnName: 'failurePercent'
          timeGrain: 'PT15M'
          refreshInterval: logRefresh
          dataUnit: 'Percent'
          evaluationRules: failureRatioRules
        }
        {
          name: 'functions-readiness-503'
          displayName: 'Readiness probe failures'
          signalKind: 'LogAnalyticsQuery'
          queryText: 'AppRequests | where AppRoleName == "${functionsHostRole}" and Url has "/api/health/readiness" and ResultCode == "503" | summarize failures = count()'
          valueColumnName: 'failures'
          timeGrain: 'PT15M'
          refreshInterval: logRefresh
          dataUnit: 'Count'
          evaluationRules: {
            degradedRule: { operator: 'GreaterThanOrEqual', threshold: 1 }
            unhealthyRule: { operator: 'GreaterThanOrEqual', threshold: 3 }
          }
        }
      ])
      dependencies: worstOf
    }
  }
  {
    name: 'dab-api'
    displayName: 'Data API builder'
    impact: 'Standard'
    signalGroups: {
      azureResource: resourceSignals(ids.dab, [replicaRestarts()])
      azureLogAnalytics: logSignals(workspaceResourceId, [
        {
          name: 'dab-5xx-ratio'
          displayName: 'HTTP 5xx ratio'
          signalKind: 'LogAnalyticsQuery'
          queryText: failureRatioQuery('Url has "${dabHost}"')
          valueColumnName: 'failurePercent'
          timeGrain: 'PT15M'
          refreshInterval: logRefresh
          dataUnit: 'Percent'
          evaluationRules: failureRatioRules
        }
      ])
      dependencies: worstOf
    }
  }
  {
    name: 'api-mcp'
    displayName: 'OAuth + MCP server'
    impact: 'Standard'
    signalGroups: {
      azureResource: resourceSignals(ids.mcp, [replicaRestarts()])
      // The Container Apps OpenTelemetry resource adds the environment as a namespace:
      // the role is '[av-env-<token>]/api-mcp'.
      azureLogAnalytics: logSignals(workspaceResourceId, [
        {
          name: 'mcp-5xx-ratio'
          displayName: 'HTTP 5xx ratio'
          signalKind: 'LogAnalyticsQuery'
          queryText: failureRatioQuery('AppRoleName endswith "api-mcp"')
          valueColumnName: 'failurePercent'
          timeGrain: 'PT15M'
          refreshInterval: logRefresh
          dataUnit: 'Percent'
          evaluationRules: failureRatioRules
        }
        {
          name: 'mcp-signing-key-errors'
          displayName: 'Signing key load failures'
          signalKind: 'LogAnalyticsQuery'
          queryText: 'union AppTraces, AppExceptions | where AppRoleName endswith "api-mcp" and SeverityLevel >= 3 and (tostring(Message) has "signing" or tostring(OuterMessage) has "signing") | summarize failures = count()'
          valueColumnName: 'failures'
          timeGrain: 'PT30M'
          refreshInterval: logRefresh
          dataUnit: 'Count'
          evaluationRules: {
            unhealthyRule: { operator: 'GreaterThanOrEqual', threshold: 1 }
          }
        }
      ])
      dependencies: worstOf
    }
  }
  {
    name: 'sql-database'
    displayName: 'Azure SQL Database'
    impact: 'Standard'
    signalGroups: {
      azureResource: {
        authenticationSetting: authSettingName
        azureResourceId: ids.sql
        resourceHealth: { enabled: 'Enabled' }
        signals: [
          {
            name: 'sql-cpu'
            displayName: 'CPU percent'
            signalKind: 'AzureResourceMetric'
            metricNamespace: 'Microsoft.Sql/servers/databases'
            metricName: 'cpu_percent'
            aggregationType: 'Maximum'
            timeGrain: 'PT5M'
            refreshInterval: 'PT5M'
            dataUnit: 'Percent'
            evaluationRules: {
              degradedRule: { operator: 'GreaterThan', threshold: 80 }
              unhealthyRule: { operator: 'GreaterThan', threshold: 95 }
            }
          }
          {
            name: 'sql-deadlocks'
            displayName: 'Deadlocks'
            signalKind: 'AzureResourceMetric'
            metricNamespace: 'Microsoft.Sql/servers/databases'
            metricName: 'deadlock'
            aggregationType: 'Total'
            timeGrain: 'PT15M'
            refreshInterval: 'PT5M'
            dataUnit: 'Count'
            evaluationRules: {
              degradedRule: { operator: 'GreaterThanOrEqual', threshold: 1 }
              unhealthyRule: { operator: 'GreaterThanOrEqual', threshold: 10 }
            }
          }
        ]
      }
    }
  }
  {
    name: 'storage'
    displayName: 'Storage account'
    impact: 'Standard'
    signalGroups: {
      azureResource: {
        authenticationSetting: authSettingName
        azureResourceId: ids.storage
        resourceHealth: { enabled: 'Enabled' }
        signals: [
          {
            name: 'storage-availability'
            displayName: 'Availability'
            signalKind: 'AzureResourceMetric'
            metricNamespace: 'Microsoft.Storage/storageAccounts'
            metricName: 'Availability'
            aggregationType: 'Average'
            timeGrain: 'PT15M'
            refreshInterval: 'PT5M'
            dataUnit: 'Percent'
            evaluationRules: {
              unhealthyRule: { operator: 'LessThan', threshold: 99 }
            }
          }
        ]
      }
    }
  }
  {
    name: 'web-pubsub'
    displayName: 'Web PubSub (Free tier)'
    impact: 'Standard'
    signalGroups: {
      azureResource: {
        authenticationSetting: authSettingName
        azureResourceId: ids.webpubsub
        resourceHealth: { enabled: 'Enabled' }
        signals: [
          {
            // Free tier allows 20 concurrent connections across all three apps.
            name: 'wps-connection-quota'
            displayName: 'Connection quota utilization'
            signalKind: 'AzureResourceMetric'
            metricNamespace: 'Microsoft.SignalRService/WebPubSub'
            metricName: 'ConnectionQuotaUtilization'
            aggregationType: 'Maximum'
            timeGrain: 'PT5M'
            refreshInterval: 'PT5M'
            dataUnit: 'Percent'
            evaluationRules: {
              degradedRule: { operator: 'GreaterThanOrEqual', threshold: 80 }
              unhealthyRule: { operator: 'GreaterThanOrEqual', threshold: 100 }
            }
          }
        ]
      }
    }
  }
  {
    // api-mcp caches its signing key, so a Key Vault outage degrades rather than breaks sign-in.
    name: 'key-vault'
    displayName: 'Key Vault (signing key)'
    impact: 'Limited'
    signalGroups: { azureResource: resourceHealthOnly(ids.keyvault) }
  }
  {
    name: 'foundry'
    displayName: 'Microsoft Foundry'
    impact: 'Standard'
    signalGroups: {
      azureResource: resourceSignals(ids.foundry, [
        countMetric('foundry-server-errors', 'Server errors', 'Microsoft.CognitiveServices/accounts', 'ServerErrors', 'Total', 'PT15M', 1, 5)
      ])
      azureLogAnalytics: logSignals(workspaceResourceId, [
        {
          name: 'guardrail-blocks'
          displayName: 'Chat guardrail blocks'
          signalKind: 'LogAnalyticsQuery'
          queryText: 'AppEvents | where Name == "Agent.GuardrailBlocked" | summarize blocks = count()'
          valueColumnName: 'blocks'
          timeGrain: 'PT15M'
          refreshInterval: logRefresh
          dataUnit: 'Count'
          evaluationRules: {
            degradedRule: { operator: 'GreaterThanOrEqual', threshold: 20 }
            unhealthyRule: { operator: 'GreaterThanOrEqual', threshold: 100 }
          }
        }
      ])
    }
  }
  {
    // SQL Change Event Streaming feeds live updates and post-checkout processing; an outage
    // delays them but does not stop browsing or checkout.
    name: 'event-hubs'
    displayName: 'Event Hubs (SQL change stream)'
    impact: 'Limited'
    signalGroups: {
      azureResource: resourceSignals(ids.eventhubs, [
        countMetric('evh-server-errors', 'Server errors', 'Microsoft.EventHub/namespaces', 'ServerErrors', 'Total', 'PT15M', 1, 10)
        countMetric('evh-throttled', 'Throttled requests', 'Microsoft.EventHub/namespaces', 'ThrottledRequests', 'Total', 'PT15M', 1, 50)
      ])
    }
  }
]

var journeyEntities = [
  { name: 'journey-storefront', displayName: 'Storefront journey', frontEnd: 'storefront-swa' }
  { name: 'journey-admin', displayName: 'Admin journey', frontEnd: 'admin-app' }
  { name: 'journey-manufacturing', displayName: 'Manufacturing journey', frontEnd: 'manufacturing-app' }
]

// Every journey depends on its front end plus the shared API tier, real-time push and AI.
var sharedJourneyDependencies = ['functions', 'dab-api', 'api-mcp', 'web-pubsub', 'foundry']

var relationships = concat(
  map(journeyEntities, j => { parent: 'adventureworks', child: j.name }),
  map(journeyEntities, j => { parent: j.name, child: j.frontEnd }),
  flatten(map(journeyEntities, j => map(sharedJourneyDependencies, d => { parent: j.name, child: d }))),
  [
    { parent: 'functions', child: 'sql-database' }
    { parent: 'functions', child: 'storage' }
    { parent: 'functions', child: 'event-hubs' }
    { parent: 'dab-api', child: 'sql-database' }
    { parent: 'api-mcp', child: 'sql-database' }
    { parent: 'api-mcp', child: 'key-vault' }
  ]
)

resource healthModel 'Microsoft.CloudHealth/healthmodels@2026-11-01' = {
  name: 'aw-health-${resourceToken}'
  location: modelLocation
  identity: {
    type: 'SystemAssigned'
  }
  properties: {}
}

// Reads metrics, Resource Health and workspace logs for every signal in this resource group.
resource healthModelReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, healthModel.id, monitoringReaderRole)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringReaderRole)
    principalId: healthModel.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource authSetting 'Microsoft.CloudHealth/healthmodels/authenticationsettings@2026-11-01' = {
  parent: healthModel
  name: authSettingName
  properties: {
    displayName: 'Health model system identity'
    authenticationKind: 'ManagedIdentity'
    managedIdentityName: 'SystemAssigned'
  }
  dependsOn: [healthModelReader]
}

resource rootEntity 'Microsoft.CloudHealth/healthmodels/entities@2026-11-01' = {
  parent: healthModel
  // Azure creates the overview's root with the model's name, not the application name.
  name: healthModel.name
  properties: {
    displayName: 'AdventureWorks health'
    impact: 'Standard'
    healthObjective: 99
    signalGroups: { dependencies: worstOf }
  }
}

resource applicationEntity 'Microsoft.CloudHealth/healthmodels/entities@2026-11-01' = {
  parent: healthModel
  name: 'adventureworks'
  properties: {
    displayName: 'AdventureWorks'
    impact: 'Standard'
    signalGroups: { dependencies: worstOf }
  }
}

resource journeys 'Microsoft.CloudHealth/healthmodels/entities@2026-11-01' = [for j in journeyEntities: {
  parent: healthModel
  name: j.name
  properties: {
    displayName: j.displayName
    impact: 'Standard'
    healthObjective: 99
    signalGroups: { dependencies: worstOf }
    // Alerts appear in Azure Monitor > Alerts; they notify only when an action group is configured.
    alerts: {
      unhealthy: union({
        severity: 'Sev2'
        description: '${j.displayName} is unhealthy. Open the aw-health model to find the failing service and signal.'
      }, empty(actionGroupId) ? {} : { actionGroupIds: [actionGroupId] })
    }
  }
}]

resource platform 'Microsoft.CloudHealth/healthmodels/entities@2026-11-01' = [for e in platformEntities: {
  parent: healthModel
  name: e.name
  properties: {
    displayName: e.displayName
    impact: e.impact
    signalGroups: e.signalGroups
  }
  dependsOn: [authSetting]
}]

resource rootToApplication 'Microsoft.CloudHealth/healthmodels/relationships@2026-11-01' = {
  parent: healthModel
  name: 'root--adventureworks'
  properties: {
    parentEntityName: rootEntity.name
    childEntityName: applicationEntity.name
  }
}

resource links 'Microsoft.CloudHealth/healthmodels/relationships@2026-11-01' = [for r in relationships: {
  parent: healthModel
  name: '${r.parent}--${r.child}'
  properties: {
    parentEntityName: r.parent
    childEntityName: r.child
  }
  dependsOn: [applicationEntity, journeys, platform]
}]

output healthModelName string = healthModel.name
