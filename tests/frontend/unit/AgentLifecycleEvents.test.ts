import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { normalizeAgentLifecycleEvent, lifecycleFromSystemMetadata, applyAgentLifecycleEvent, agentStatusLabel } from '~/utils/agentLifecycle'
import type { IndustrialController } from '~/types/domain'

// AgentLifecycleChanged (backend AgentLifecycleBroadcastDto) updates the controller list at once.
const dto = {
  clientPcId: 'pc-1', machineIdentifier: 'MID-1', hostname: 'IPC-1', phase: 'stopping', state: 'stopped',
  level: 'Info', message: 'Service stopping', sessionId: 's1', stopReason: 'service_restart', stopInitiator: 'operator',
  atUtc: '2026-11-13T01:00:00Z'
}

const controller = (): IndustrialController => ({
  id: 'pc-1', name: 'IPC-1', hostname: 'IPC-1', macAddress: '', telemetry: { isOnline: true }
})

describe('agent lifecycle', () => {
  it('normalizes the hub payload (either casing) and ignores one without a client PC', () => {
    expect(normalizeAgentLifecycleEvent(dto)).toMatchObject({ clientPcId: 'pc-1', phase: 'stopping', state: 'stopped', stopReason: 'service_restart', at: '2026-11-13T01:00:00Z' })
    expect(normalizeAgentLifecycleEvent({ ClientPcId: 'pc-2', Phase: 'started', State: 'online' })).toMatchObject({ clientPcId: 'pc-2', state: 'online' })
    expect(normalizeAgentLifecycleEvent({ phase: 'started' })).toBeNull()
  })

  it('a graceful stop marks the controller stopped at once; a start marks it online', () => {
    const list = [controller()]
    expect(applyAgentLifecycleEvent(list, normalizeAgentLifecycleEvent(dto)!)).toBe(true)
    expect(list[0]!.telemetry!.isOnline).toBe(false)
    expect(agentStatusLabel(list[0]!)).toBe('Stopped')
    applyAgentLifecycleEvent(list, normalizeAgentLifecycleEvent({ ...dto, phase: 'started', state: 'online', atUtc: '2026-11-13T01:05:00Z' })!)
    expect(agentStatusLabel(list[0]!)).toBe('Online')
    expect(list[0]!.lastOnline).toBe('2026-11-13T01:05:00Z')
    applyAgentLifecycleEvent(list, normalizeAgentLifecycleEvent({ ...dto, phase: 'connection_lost', state: 'offline' })!)
    expect(agentStatusLabel(list[0]!)).toBe('Offline')
  })

  it('reports an unknown controller so the list can be reloaded', () => {
    expect(applyAgentLifecycleEvent([controller()], normalizeAgentLifecycleEvent({ ...dto, clientPcId: 'pc-new' })!)).toBe(false)
  })

  it('reads the stored state from systemMetadata.AgentLifecycle', () => {
    expect(lifecycleFromSystemMetadata({ AgentLifecycle: { State: 'stopped', SessionId: 's1', LastEventAtUtc: 't', PreviousRunClassification: 'agent_crash' } }))
      .toMatchObject({ state: 'stopped', sessionId: 's1', at: 't', previousRunClassification: 'agent_crash' })
    expect(lifecycleFromSystemMetadata({})).toBeUndefined()
  })

  it('the SignalR provider subscribes to AgentLifecycleChanged', () => {
    const source = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/services/maintenance/HeimdallSignalRMaintenanceProvider.ts'), 'utf-8')
    expect(source).toContain("on('AgentLifecycleChanged'")
  })
})
