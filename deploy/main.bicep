// Reva AI Runtime Authorization for Azure API Management, version 2.0.0.
//
// Adds the reva-auth-token named value and the two policy fragments to an existing
// API Management instance (classic or v2 tier). It does not change any policy:
// include the fragments where they should run (see README.md, "Turn it on").
//
//   az deployment group create -g <resource group> -f deploy/main.bicep \
//     -p apimName=<instance> revaAuthToken=<token>
//
// or, with the token in Key Vault (recommended):
//
//   az deployment group create -g <resource group> -f deploy/main.bicep \
//     -p apimName=<instance> keyVaultSecretId=https://<vault>.vault.azure.net/secrets/reva-auth-token

@description('Name of the existing API Management instance.')
param apimName string

@secure()
@description('Reva auth token, from the Reva console under Settings. Leave empty when keyVaultSecretId is set.')
param revaAuthToken string = ''

@description('Versionless Key Vault secret identifier that holds the Reva auth token. The instance\'s managed identity needs the Key Vault Secrets User role on it.')
param keyVaultSecretId string = ''

@description('Client id of the user-assigned managed identity that reads Key Vault. Empty uses the system-assigned identity.')
param keyVaultIdentityClientId string = ''

var useKeyVault = !empty(keyVaultSecretId)

resource apim 'Microsoft.ApiManagement/service@2024-05-01' existing = {
  name: apimName
}

resource revaTokenValue 'Microsoft.ApiManagement/service/namedValues@2024-05-01' = {
  parent: apim
  name: 'reva-auth-token'
  properties: useKeyVault ? {
    displayName: 'reva-auth-token'
    secret: true
    keyVault: {
      secretIdentifier: keyVaultSecretId
      identityClientId: empty(keyVaultIdentityClientId) ? null : keyVaultIdentityClientId
    }
    tags: [
      'reva'
    ]
  } : {
    displayName: 'reva-auth-token'
    secret: true
    value: revaAuthToken
    tags: [
      'reva'
    ]
  }
}

resource authorizeFragment 'Microsoft.ApiManagement/service/policyFragments@2024-05-01' = {
  parent: apim
  name: 'reva-authorize'
  properties: {
    description: 'Reva AI Runtime Authorization 2.0.0: asks Reva whether an LLM, MCP tools/call or A2A call may go through. Include in <inbound>.'
    format: 'rawxml'
    value: loadTextContent('../policy/reva-authorize.xml')
  }
  dependsOn: [
    revaTokenValue
  ]
}

resource summarizeFragment 'Microsoft.ApiManagement/service/policyFragments@2024-05-01' = {
  parent: apim
  name: 'reva-summarize'
  properties: {
    description: 'Reva AI Runtime Authorization 2.0.0: returns the transaction token to the caller and tells Reva a turn is complete. Include in <outbound>.'
    format: 'rawxml'
    value: loadTextContent('../policy/reva-summarize.xml')
  }
  dependsOn: [
    revaTokenValue
  ]
}

output nextStep string = 'Add <include-fragment fragment-id="reva-authorize" /> to <inbound> and <include-fragment fragment-id="reva-summarize" /> to <outbound> at All APIs, product or API scope. Start with <set-variable name="reva-monitor-mode" value="true" /> before the inbound include.'
