targetScope = 'resourceGroup'

@minValue(1)
@description('Approved monthly budget in whole units of the Azure billing currency.')
param monthlyAmount int

@secure()
@minLength(3)
@description('Approved operations or FinOps notification email address.')
param notificationEmail string

@description('First day of the starting month at 00:00 UTC, ISO 8601.')
param startDate string

@description('Approved expiry date in UTC, ISO 8601.')
param endDate string

var retailFlowGroup = contains(['rg-retailflow-demo', 'rg-retailflow-staging'], resourceGroup().name)

resource budget 'Microsoft.Consumption/budgets@2024-08-01' = if (retailFlowGroup) {
  name: 'retailflow-monthly-cost'
  properties: {
    category: 'Cost'
    timeGrain: 'Monthly'
    amount: monthlyAmount
    timePeriod: { startDate: startDate, endDate: endDate }
    notifications: {
      actual50: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 50
        thresholdType: 'Actual'
        contactEmails: [notificationEmail]
      }
      actual80: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 80
        thresholdType: 'Actual'
        contactEmails: [notificationEmail]
      }
      actual100: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 100
        thresholdType: 'Actual'
        contactEmails: [notificationEmail]
      }
      forecast100: {
        enabled: true
        operator: 'GreaterThanOrEqualTo'
        threshold: 100
        thresholdType: 'Forecasted'
        contactEmails: [notificationEmail]
      }
    }
  }
}
