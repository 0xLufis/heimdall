import { describe, it, expect, vi } from 'vitest'

vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import { mapBackendTicketToStore, upsertTicketInStore, findCachedTicket , SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'
import { machineAlarmFields } from '~/utils/backendTicketFields'

// The backend stores probes, the snapshot and the change history as JSON strings; the BFF mapper
// used to drop alarmCode, controllerSource and the probes, and passed the history through as a string.
const probesJson = JSON.stringify([{
  ProbeId: 'PROBE-SPINDLE-TEMP', DatapointKey: 'MAIN.Spindle.Temp', MetricName: 'Spindle temperature',
  NumericValue: 92.5, Unit: '°C', NominalLow: 20, NominalHigh: 80, TriggerStatus: 'ThresholdExceeded',
  SampledAt: '2026-11-13T00:00:00Z', ProbeBuffer: [{ Timestamp: '2026-11-13T00:00:00Z', Value: 92.5 }]
}])

describe('backend ticket mapping: machine-raised fields', () => {
  it('keeps alarm code, PLC error, controller source, component and parsed probes', () => {
    const t = mapBackendTicketToStore({
      id: 't-alarm', title: 'Overheat', alarmCode: 'ERR_OVERHEAT', plcErrorId: '0x8001',
      controllerSource: '192.168.1.110.1.1:851', targetComponentBmk: '-M1', telemetryProbesJson: probesJson
    })
    expect(t).toMatchObject({ alarmCode: 'ERR_OVERHEAT', plcErrorId: '0x8001', controllerSource: '192.168.1.110.1.1:851', targetComponentBmk: '-M1' })
    expect(t.telemetryProbes).toEqual([expect.objectContaining({
      probeId: 'PROBE-SPINDLE-TEMP', metricName: 'Spindle temperature', numericValue: 92.5, unit: '°C',
      nominalHigh: 80, triggerStatus: 'ThresholdExceeded', probeBuffer: [{ timestamp: '2026-11-13T00:00:00Z', value: 92.5 }]
    })])
  })

  it('parses the JSON string columns and maps backend comments', () => {
    const t = mapBackendTicketToStore({
      id: 't-json', title: 'x',
      telemetrySnapshot: '{"timestamp":"t","metrics":{"rpm":1200}}',
      changeHistory: '[{"id":"c1","timestamp":"t","changedBy":"PLC","field":"status","oldValue":"Open","newValue":"Closed","note":"Auto-closed"}]',
      comments: [{ id: 'k1', author: 'PLC', content: 'closed', createdAt: 't' }]
    })
    expect(t.telemetrySnapshot).toEqual({ timestamp: 't', metrics: { rpm: 1200 } })
    expect(t.changeHistory).toEqual([expect.objectContaining({ changedBy: 'PLC', newValue: 'Closed' })])
    expect(t.comments).toEqual([expect.objectContaining({ id: 'k1', ticketId: 't-json', authorName: 'PLC', content: 'closed' })])
  })

  it('tolerates unreadable JSON columns', () => {
    const t = mapBackendTicketToStore({ id: 't-bad', title: 'x', telemetryProbesJson: '{not json', changeHistory: 'nope' })
    expect(t.telemetryProbes).toEqual([])
    expect(t.changeHistory).toEqual([])
  })

  it('a backend response without comments does not wipe the cached ones', () => {
    upsertTicketInStore({ ...mapBackendTicketToStore({ id: 't-keep', title: 'x' }), comments: [{ id: 'c', ticketId: 't-keep', authorUserId: 'u', authorName: 'U', content: 'hi', createdAt: 't' }] })
    upsertTicketInStore(mapBackendTicketToStore({ id: 't-keep', title: 'y' }))
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, 't-keep')).toMatchObject({ title: 'y', comments: [expect.objectContaining({ content: 'hi' })] })
  })

  it('keeps the reported error and the resolved, versioned error definition', () => {
    const t = mapBackendTicketToStore({
      id: 't-def', title: 'x', alarmCode: '4012', reportedErrorNumber: 4012, reportedCatalogRevision: 1,
      errorResolution: 'CatalogRevision', errorDefinitionId: 'def-1', errorDefinitionVersion: 1, errorCatalogRevision: 1,
      errorDefinition: { templateId: 'def-1', version: 1, catalogRevision: 1, errorCode: 'E_GRIPPER_TIMEOUT', numericCode: 4012, shortDescription: 'Gripper timeout', isRetired: false }
    })
    expect(t).toMatchObject({
      alarmCode: '4012', reportedErrorNumber: 4012, reportedCatalogRevision: 1, errorResolution: 'CatalogRevision',
      errorDefinitionId: 'def-1', errorDefinitionVersion: 1, errorCatalogRevision: 1,
      errorDefinition: { definitionId: 'def-1', version: 1, errorCode: 'E_GRIPPER_TIMEOUT', numericCode: 4012, shortDescription: 'Gripper timeout' }
    })
    // Unknown resolution kinds and missing snapshots map to null.
    expect(machineAlarmFields({ ErrorResolution: 'Bogus' })).toMatchObject({ errorResolution: null, errorDefinition: null })
    expect(machineAlarmFields({ ErrorResolution: 'Unresolved', AlarmCode: 'ALM-X' })).toMatchObject({ errorResolution: 'Unresolved', alarmCode: 'ALM-X' })
  })

  it('the SignalR provider reads the same fields', () => {
    expect(machineAlarmFields({ AlarmCode: 'A1', ControllerSource: 'opc.tcp://plc', TelemetryProbesJson: probesJson }).telemetryProbes).toHaveLength(1)
  })
})
