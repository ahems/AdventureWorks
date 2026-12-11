// Destination for Azure SQL Change Event Streaming (CES) and source for the Functions
// DatabaseChanges trigger. CES can only stream to public Event Hubs endpoints (private and
// service endpoints are unsupported), so public network access stays enabled; local (SAS)
// auth is disabled and only Entra-authenticated, hub-scoped role holders can send or receive.
param namespaceName string
param location string = resourceGroup().location
param identityName string
param eventHubName string = 'sql-changes'
param consumerGroupName string = 'functions'

resource azidentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: identityName
}

// Standard tier is the minimum that exposes the Kafka endpoint CES uses (port 9093).
resource namespace 'Microsoft.EventHub/namespaces@2024-01-01' = {
  name: namespaceName
  location: location
  sku: {
    name: 'Standard'
    tier: 'Standard'
    capacity: 1
  }
  properties: {
    disableLocalAuth: true
    // Event Hubs rejects '1.3' at deployment (InvalidMinTLSValue); 1.2 is the highest supported minimum.
    minimumTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    kafkaEnabled: true
    isAutoInflateEnabled: false
  }
}

resource hub 'Microsoft.EventHub/namespaces/eventhubs@2024-01-01' = {
  parent: namespace
  name: eventHubName
  properties: {
    partitionCount: 2
    messageRetentionInDays: 1
  }
}

resource consumerGroup 'Microsoft.EventHub/namespaces/eventhubs/consumergroups@2024-01-01' = {
  parent: hub
  name: consumerGroupName
}

// The runtime identity is also the SQL logical server's primary identity, which CES uses for
// its 'Managed Identity' database scoped credential, so one identity both sends (SQL) and
// receives (Functions). Both roles are scoped to this hub only.
resource dataSender 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(hub.id, azidentity.id, '2b629674-e913-4c01-ae53-ef4638d8f975')
  scope: hub
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '2b629674-e913-4c01-ae53-ef4638d8f975') // Azure Event Hubs Data Sender
    principalId: azidentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource dataReceiver 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(hub.id, azidentity.id, 'a638d3c7-ab3a-418d-83e6-5f17a39d4fde')
  scope: hub
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a638d3c7-ab3a-418d-83e6-5f17a39d4fde') // Azure Event Hubs Data Receiver
    principalId: azidentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

output namespaceName string = namespace.name
output namespaceId string = namespace.id
output eventHubName string = hub.name
output consumerGroupName string = consumerGroup.name
