import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest'
import { useLauncher } from '~/composables/useLauncher'
import { useShortcuts } from '~/composables/useShortcuts'
import { getFeatureFlags, featureFlags } from '~~/server/utils/featureFlags'
import { listCachedTickets , SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'
import * as technicianRulesStore from '~~/server/utils/technicianRulesStore'
import * as telemetryCacheStore from '~~/server/utils/telemetryMetrics'
import { ExternalEnterpriseMaintenanceAdapter } from '~/services/maintenance/ExternalEnterpriseMaintenanceAdapter'

vi.mock('~~/server/utils/backendFetch', () => ({ backendFetch: vi.fn(async () => []) }))

describe('Composables Review and Dev Gating Suite', () => {
  const originalEnv = { ...process.env }

  beforeEach(() => {
    process.env = { ...originalEnv }
  })

  afterEach(() => {
    process.env = { ...originalEnv }
  })

  describe('useLauncher Composable', () => {
    it('opens with a query and scope, closes and toggles', () => {
      const { isOpen, openRequest, open, close, toggle } = useLauncher()

      close()
      expect(isOpen.value).toBe(false)

      const before = openRequest.value.nonce
      open({ raw: 'op30', scope: 'stations' })
      expect(isOpen.value).toBe(true)
      expect(openRequest.value).toMatchObject({ raw: 'op30', scope: 'stations', nonce: before + 1 })

      close()
      expect(isOpen.value).toBe(false)

      toggle()
      expect(isOpen.value).toBe(true)
      toggle()
      expect(isOpen.value).toBe(false)
    })
  })

  describe('useShortcuts Composable', () => {
    it('returns platform meta symbol and labels', () => {
      const { metaSymbol, macOS } = useShortcuts()
      expect(typeof metaSymbol.value).toBe('string')
      expect(macOS).toBeDefined()
    })
  })

  describe('Server Store Feature Gating', () => {
    it('provides ticket store structure in development mode', () => {
      process.env.NODE_ENV = 'development'
      process.env.HEIMDALL_ENABLE_DEV = 'true'

      expect(featureFlags.enableDevFeatures).toBe(true)
      const tickets = listCachedTickets(SYSTEM_TICKET_SCOPE)
      expect(Array.isArray(tickets)).toBe(true)
    })

    it('provides the simulated teams status; BFF-local rules and absences are gone', () => {
      const teams = technicianRulesStore.getTeamsOooStatuses()
      expect(Array.isArray(teams)).toBe(true)
      // Fixture technician rules used to load in every build; rules live in the backend now.
      for (const removed of ['getAllRules', 'createRule', 'getAllAbsences', 'createAbsence', 'isPersonAvailable']) {
        expect(removed in technicianRulesStore).toBe(false)
      }
    })

    it('has no synthetic telemetry series generator, and built-in metrics name no invented controllers', async () => {
      expect('getCachedTelemetryDatapoints' in telemetryCacheStore).toBe(false)
      expect('recordCachedTelemetryDatapoint' in telemetryCacheStore).toBe(false)
      for (const m of telemetryCacheStore.BUILTIN_METRICS) {
        expect(m.activeControllers ?? []).toEqual([])
      }
      const catalog = await telemetryCacheStore.getTelemetryDataPointCatalog({} as any)
      expect(catalog.every(c => c.activeControllers.length === 0)).toBe(true)
      expect(await telemetryCacheStore.getTelemetryDataPointCatalog({} as any, { controllerId: 'ctrl-op20-ads' })).toEqual([])
    })
  })

  describe('ExternalEnterpriseMaintenanceAdapter Contract', () => {
    it('implements IMaintenanceService with valid empty fallbacks', async () => {
      const adapter = new ExternalEnterpriseMaintenanceAdapter({
        systemType: 'SAP_PM',
        endpointUrl: 'https://sap.internal.factory/api'
      })

      const tickets = await adapter.getTickets()
      expect(tickets).toEqual([])

      const ticket = await adapter.getTicketById('any')
      expect(ticket).toBeNull()

      const metrics = await adapter.getMetrics()
      expect(metrics.totalTickets).toBe(0)
      expect(metrics.slaCompliancePercent).toBeNull()

      const created = await adapter.createTicket({
        title: 'Hydraulic leak',
        description: 'Line 2 pump leak',
        priority: 'High'
      })
      expect(created.title).toBe('Hydraulic leak')
      expect(created.status).toBe('Open')

      const comment = await adapter.addComment(created.id, 'Tester', 'Inspecting pump')
      expect(comment.ticketId).toBe(created.id)
      expect(comment.authorName).toBe('Tester')

      const unsub = adapter.subscribeToEvents(() => {})
      expect(typeof unsub).toBe('function')
      unsub()
    })
  })
})
