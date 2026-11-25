import { describe, it, expect, beforeEach, afterEach } from 'vitest'
import { demoFleetEnabled, machinesStore } from '../../../src/frontend/web/server/utils/machinesStore'

describe('Machine Operational Status & Decommissioning (docs/TODO/machines.TODO.md)', () => {
  const actor = {
    id: 'u-eng-01',
    name: 'Lead Controls Engineer'
  }

  beforeEach(() => {
    machinesStore.reset()
  })

  describe('the demo fleet is dev-only (review terminal-08)', () => {
    const ORIGINAL_ENV = { ...process.env }
    afterEach(() => {
      process.env = { ...ORIGINAL_ENV }
      machinesStore.reset()
    })

    it('is empty outside explicit dev mode, so no demo station answers in production', () => {
      delete process.env.VITEST
      delete process.env.HEIMDALL_ENABLE_DEV
      expect(demoFleetEnabled()).toBe(false)
      machinesStore.reset()
      expect(machinesStore.getAllMachines({ includeDecommissioned: true })).toEqual([])
      expect(machinesStore.getMachineById('STATION-OP10-01')).toBeUndefined()
      expect(machinesStore.getMachineById('10101010-1010-1010-1010-101010101010')).toBeUndefined()
    })

    it('is loaded with HEIMDALL_ENABLE_DEV=true', () => {
      delete process.env.VITEST
      process.env.HEIMDALL_ENABLE_DEV = 'true'
      machinesStore.reset()
      expect(machinesStore.getMachineById('STATION-OP10-01')?.displayName).toBe('OP-10 CNC Machining Cell')
    })
  })

  // -------------------------------------------------------------------------
  // 1. Machine Operational Status Hierarchy
  // -------------------------------------------------------------------------
  describe('Machine Operational Statuses and Filtering', () => {
    it('seeds machines with diverse operational statuses: active, inactive, maintenance, decommissioned', () => {
      const all = machinesStore.getAllMachines({ includeDecommissioned: true })
      expect(all.length).toBeGreaterThanOrEqual(7)

      const statuses = new Set(all.map(m => m.status))
      expect(statuses.has('active')).toBe(true)
      expect(statuses.has('inactive')).toBe(true)
      expect(statuses.has('maintenance')).toBe(true)
      expect(statuses.has('decommissioned')).toBe(true)
    })

    it('defaults to active floor view by excluding decommissioned and dismantled machines', () => {
      const activeFloor = machinesStore.getAllMachines()
      expect(activeFloor.every(m => m.status !== 'decommissioned' && m.status !== 'dismantled')).toBe(true)

      const all = machinesStore.getAllMachines({ includeDecommissioned: true })
      expect(all.length).toBeGreaterThan(activeFloor.length)
      expect(all.some(m => m.status === 'decommissioned')).toBe(true)
    })

    it('filters machines accurately by specific status', () => {
      const maintenanceMachines = machinesStore.getAllMachines({ status: 'maintenance' })
      expect(maintenanceMachines.length).toBeGreaterThan(0)
      expect(maintenanceMachines.every(m => m.status === 'maintenance')).toBe(true)

      const decommissionedMachines = machinesStore.getAllMachines({ status: 'decommissioned' })
      expect(decommissionedMachines.length).toBeGreaterThan(0)
      expect(decommissionedMachines.every(m => m.status === 'decommissioned')).toBe(true)
    })

    it('updates operational status between valid floor states', () => {
      const machineId = '11111111-1111-1111-1111-111111111111'
      const updated = machinesStore.updateMachineStatus(machineId, 'maintenance', actor)
      expect(updated.status).toBe('maintenance')

      const fetched = machinesStore.getMachineById(machineId)
      expect(fetched?.status).toBe('maintenance')

      // Can transition to inactive
      const inactive = machinesStore.updateMachineStatus(machineId, 'inactive', actor)
      expect(inactive.status).toBe('inactive')

      // Can transition back to active
      const active = machinesStore.updateMachineStatus(machineId, 'active', actor)
      expect(active.status).toBe('active')
    })

    it('throws error when attempting to update status of non-existent machine', () => {
      expect(() => {
        machinesStore.updateMachineStatus('non-existent-id', 'active', actor)
      }).toThrow('Machine with ID "non-existent-id" was not found.')
    })
  })

  // -------------------------------------------------------------------------
  // 2. Machine Decommissioning & Dismantling
  // -------------------------------------------------------------------------
})
