import { defineEventHandler } from 'h3'
import { getAzureSsoConfig } from '../../../utils/auth'
import { isSsoSimulationEnabled } from '../../../utils/devMode'

export default defineEventHandler((_event) => {
  const config = getAzureSsoConfig()
  const allowMockSimulation = isSsoSimulationEnabled()

  return {
    enabled: config.isConfigured || allowMockSimulation,
    provider: 'microsoft',
    providerName: 'Microsoft Entra ID (Azure SSO)',
    tenantId: config.tenantId,
    isConfigured: config.isConfigured,
    allowMockSimulation
  }
})
