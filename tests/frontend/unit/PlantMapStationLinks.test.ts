import { describe, it, expect, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

vi.mock('~/services/maintenance', () => ({
  getMaintenanceService: () => ({ subscribeToEvents: () => () => {} })
}))

import { pinStationsByHandle } from '~/utils/mapPinStations'
import { useStationTelemetry } from '~/composables/useStationTelemetry'
import StationTelemetryBubble from '~/components/map/StationTelemetryBubble.vue'
import type { MaintenanceTicket } from '~/types/maintenance'

/**
 * UI review r10, B2 plant map: NV-L1-OP030 with two open tickets had no highlighted pin (tickets name the machine id,
 * the pin only its DXF handle), a pin popup said "1 Active" over three listed tickets, and no way led from a pin to
 * the station page.
 */
const MACHINE = 'de30de30-d6c3-4c4c-9a9a-000000000030'
const ticket = (over: Partial<MaintenanceTicket>): MaintenanceTicket => ({
  id: 't', ticketNumber: 'TKT-1', title: 'Bead uneven', status: 'Open', priority: 'High', createdAt: '2026-11-26T08:00:00Z', updatedAt: '2026-11-26T08:00:00Z',
  comments: [], attachments: [], tags: [], ...over
} as MaintenanceTicket)

describe('pin → machine', () => {
  it('maps a machine pin and a controller pin to the machine and its ticket keys', () => {
    const map = pinStationsByHandle(
      [{ id: MACHINE, name: 'Trickle Resin Dispensing Cell', customIdentifier: 'NV-L1-OP030', pinnedObjectHandle: 'l01-op030' }, { id: 'm-2', name: 'Cell 2' }],
      [{ pinnedObjectHandle: 'IPC-1', controlledMachines: [{ id: 'm-2' }] }]
    )
    expect(map['L01-OP030']).toEqual({ machineId: MACHINE, keys: [MACHINE, 'NV-L1-OP030', 'Trickle Resin Dispensing Cell'] })
    expect(map['IPC-1']).toEqual({ machineId: 'm-2', keys: ['m-2', 'Cell 2'] })
  })
})

describe('station SLA of a pin', () => {
  it('counts tickets that name the machine id, and lists only the open ones', () => {
    const tickets = [
      ticket({ id: 'a', stationId: MACHINE }),
      ticket({ id: 'b', stationId: MACHINE, status: 'InProgress' }),
      ticket({ id: 'c', stationId: MACHINE, status: 'Closed' })
    ]
    const withoutAliases = useStationTelemetry().getStationSla('L01-OP030', tickets)
    expect(withoutAliases.openTickets).toBe(0)
    const sla = useStationTelemetry().getStationSla('L01-OP030', tickets, [MACHINE, 'NV-L1-OP030'])
    expect(sla.openTickets).toBe(2)
    expect(sla.tickets.map(t => t.id)).toEqual(['a', 'b'])
    expect(sla.totalTickets).toBe(3)
  })
})

describe('pin popup', () => {
  it('"Open station" leads to the station page when the pin has a machine', () => {
    const stubs = { NuxtLink: { props: ['to'], template: '<a :href="to" v-bind="$attrs"><slot /></a>' } }
    const w = mount(StationTelemetryBubble, { props: { handle: 'L01-OP030', stationPath: `/dashboard/machines/${MACHINE}` }, global: { stubs } })
    expect(w.get('[data-testid="bubble-open-station"]').attributes('href')).toBe(`/dashboard/machines/${MACHINE}`)
    const none = mount(StationTelemetryBubble, { props: { handle: 'X-1' }, global: { stubs } })
    expect(none.find('[data-testid="bubble-open-station"]').exists()).toBe(false)
  })

  it('the overlays and the map page pass the pin stations through', () => {
    const app = resolve(__dirname, '../../../src/frontend/web/app')
    expect(readFileSync(resolve(app, 'components/map/MapStationOverlays.vue'), 'utf8')).toContain(':station-path="stationPathOf(card.handle)"')
    expect(readFileSync(resolve(app, 'components/map/InteractiveMapCanvas.vue'), 'utf8')).toContain(':pin-stations="pinStations"')
    const page = readFileSync(resolve(app, 'pages/dashboard/map.vue'), 'utf8')
    expect(page).toContain(':pin-stations="pinStations"')
    expect(page).toContain('data-testid="map-open-station"')
  })
})
