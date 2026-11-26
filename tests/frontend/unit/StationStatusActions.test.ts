import { describe, it, expect } from 'vitest'
import { stationStatusActions } from '~/utils/stationStatus'

// The station page offers the status changes of MachineController.UpdateMachineStatus (security review r9 B-2):
// active / maintenance with MaintenanceOperations, inactive and bringing a retired station back with
// EndpointConfigManagement.
const allowed = (current: string | null, role: string) =>
  stationStatusActions(current, role).filter(a => !a.refusal).map(a => `${a.label}->${a.status}`)
const refused = (current: string | null, role: string) =>
  stationStatusActions(current, role).filter(a => a.refusal).map(a => a.label)

describe('stationStatusActions', () => {
  it('a technician toggles maintenance but cannot take a station out of use', () => {
    expect(allowed('active', 'technician')).toEqual(['Set to maintenance->maintenance'])
    expect(refused('active', 'technician')).toEqual(['Set inactive'])
    expect(allowed('maintenance', 'technician')).toEqual(['End maintenance->active'])
    expect(stationStatusActions('active', 'technician').find(a => a.status === 'inactive')!.refusal).toContain('Controls Engineer')
  })

  it('an engineer may also set a station inactive, and anyone operating reactivates an inactive one', () => {
    expect(allowed('Active', 'engineer')).toEqual(['Set to maintenance->maintenance', 'Set inactive->inactive'])
    expect(allowed('inactive', 'technician')).toEqual(['Set to maintenance->maintenance', 'Reactivate->active'])
  })

  it('a retired station only offers "Return to service", and only to roles that configure stations', () => {
    expect(allowed('decommissioned', 'engineer')).toEqual(['Return to service->active'])
    expect(allowed('dismantled', 'system_admin')).toEqual(['Return to service->active'])
    expect(refused('decommissioned', 'technician')).toEqual(['Return to service'])
  })

  it('never offers a retired status, and refuses everything to an unknown role (fail closed)', () => {
    for (const current of ['active', 'maintenance', 'inactive', 'decommissioned', null]) {
      expect(stationStatusActions(current, 'engineer').map(a => a.status).every(s => ['active', 'maintenance', 'inactive'].includes(s))).toBe(true)
      expect(allowed(current, 'not-a-role')).toEqual([])
    }
  })
})
