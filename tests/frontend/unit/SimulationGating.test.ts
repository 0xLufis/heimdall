import { describe, it, expect, beforeEach, afterEach } from 'vitest'
import {
  getFeatureFlags,
  assertSimulationEnabled,
  assertDevFeaturesEnabled
} from '~~/server/utils/featureFlags'
import { useFeatureFlags, getAppFeatureFlags } from '~/composables/useFeatureFlags'
import simulatorHandler from '~~/server/api/simulator/[...action]'

// The ticket template catalogue moved to the backend: TicketTemplatesBackend.test.ts.
describe('Simulation Gating Suite', () => {
  const originalEnv = { ...process.env }

  beforeEach(() => {
    process.env = { ...originalEnv }
  })

  afterEach(() => {
    process.env = { ...originalEnv }
  })

  describe('Simulation Feature Gating (SIM-GATE-001, 002, 003)', () => {
    it('assertSimulationEnabled throws 403 when HEIMDALL_ENABLE_SIMULATION is false', () => {
      process.env.NODE_ENV = 'development'
      process.env.HEIMDALL_ENABLE_DEV = 'true'
      process.env.HEIMDALL_ENABLE_SIMULATION = 'false'

      expect(() => assertSimulationEnabled()).toThrowError(/Forbidden: Simulation features are disabled/)
    })

    it('assertSimulationEnabled throws 403 in production when simulation is not enabled', () => {
      process.env.NODE_ENV = 'production'
      delete process.env.HEIMDALL_ENABLE_SIMULATION
      delete process.env.HEIMDALL_ENABLE_DEV

      expect(() => assertSimulationEnabled()).toThrowError(/Forbidden: Simulation features are disabled/)
    })

    it('assertSimulationEnabled does not throw when simulation is enabled', () => {
      process.env.NODE_ENV = 'development'
      process.env.HEIMDALL_ENABLE_DEV = 'true'
      process.env.HEIMDALL_ENABLE_SIMULATION = 'true'

      expect(() => assertSimulationEnabled()).not.toThrow()
    })

    it('rejects /api/simulator/* with 403 when simulation is disabled', async () => {
      process.env.NODE_ENV = 'development'
      process.env.HEIMDALL_ENABLE_DEV = 'true'
      process.env.HEIMDALL_ENABLE_SIMULATION = 'false'

      const mockEvent = {
        context: { params: { action: 'status' } },
        method: 'GET'
      } as any

      await expect(simulatorHandler(mockEvent)).rejects.toMatchObject({
        statusCode: 403
      })
    })

    it('useFeatureFlags exposes enableSimulation reactive property', () => {
      process.env.NODE_ENV = 'development'
      process.env.HEIMDALL_ENABLE_DEV = 'true'
      process.env.HEIMDALL_ENABLE_SIMULATION = 'true'

      const flags = useFeatureFlags()
      expect(flags.enableSimulation.value).toBe(true)

      process.env.HEIMDALL_ENABLE_SIMULATION = 'false'
      expect(getAppFeatureFlags().enableSimulation).toBe(false)
    })
  })
})
