import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { mount } from '@vue/test-utils'
import {
  normalizeAgentLifecycleEvent, lifecycleFromSystemMetadata, applyAgentLifecycleEvent, agentStatusLabel,
  lifecycleTimelineFromSystemMetadata, lifecycleEntrySeverity, previousRunLabel, formatDowntime, mergeTimelineEntry, timelineEntryFromEvent
} from '~/utils/agentLifecycle'
import AgentLifecycleTimeline from '~/components/controllers/AgentLifecycleTimeline.vue'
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

  // Stored state as the backend folds it (AgentLifecycleIngestor.Apply).
  const metadata = {
    AgentLifecycle: {
      State: 'online', SessionId: 's3', LastEventAtUtc: '2026-11-13T02:00:00Z', PreviousRunClassification: 'unexpected_shutdown',
      LastStart: {
        EventId: 'lifecycle:s3:started', SessionId: 's3', Level: 'Warning', Message: 'Agent started after an unexpected shutdown', AtUtc: '2026-11-13T02:00:00Z',
        Payload: { schema: 'heimdall.lifecycle/1', phase: 'started', agentVersion: '1.4.0', previous: { classification: 'unexpected_shutdown', cause: 'power_loss_or_reset', downtimeSeconds: 412, initiator: 'none' } }
      },
      LastConnectionLost: { EventId: 'lifecycle:s2:connection_lost', SessionId: 's2', Level: 'Warning', Message: 'Connection lost', AtUtc: '2026-11-13T01:50:00Z', Payload: { phase: 'connection_lost' } },
      LastStop: {
        EventId: 'lifecycle:s1:stopping', SessionId: 's1', Level: 'Info', Message: 'Service stopping', AtUtc: '2026-11-12T22:00:00Z',
        Payload: { phase: 'stopping', stop: { reason: 'service_restart', initiator: 'operator', initiatedBy: 'PLANT\\jdoe' } }
      }
    }
  }

  it('builds the timeline from systemMetadata.AgentLifecycle, newest first, with the previous run classification', () => {
    const timeline = lifecycleTimelineFromSystemMetadata(metadata)
    expect(timeline.map(e => e.phase)).toEqual(['started', 'connection_lost', 'stopping'])
    expect(timeline[0]).toMatchObject({ previousClassification: 'unexpected_shutdown', previousCause: 'power_loss_or_reset', downtimeSeconds: 412, agentVersion: '1.4.0' })
    expect(timeline[1]!.isLastWill).toBe(true)
    expect(timeline[2]).toMatchObject({ stopReason: 'service_restart', stopInitiator: 'operator', stopInitiatedBy: 'PLANT\\jdoe' })
    expect(lifecycleTimelineFromSystemMetadata({})).toEqual([])
  })

  it('labels and colours how the previous run ended (crash, kill, power loss / OS crash)', () => {
    expect(previousRunLabel('unexpected_shutdown', 'power_loss_or_reset')).toBe('Unexpected shutdown: Power loss or hard reset')
    expect(previousRunLabel('unexpected_shutdown', 'os_crash')).toMatch(/OS crash/)
    expect(previousRunLabel('agent_crash')).toBe('Agent crashed')
    expect(lifecycleEntrySeverity({ phase: 'started', previousClassification: 'unexpected_shutdown', stopReason: null })).toBe('critical')
    expect(lifecycleEntrySeverity({ phase: 'started', previousClassification: 'agent_crash', stopReason: null })).toBe('error')
    expect(lifecycleEntrySeverity({ phase: 'started', previousClassification: 'service_stop', stopReason: null })).toBe('info')
    expect(lifecycleEntrySeverity({ phase: 'connection_lost', previousClassification: null, stopReason: null })).toBe('warning')
    expect(formatDowntime(412)).toBe('6 min')
    expect(formatDowntime(90061)).toBe('1 d 1 h')
  })

  it('adds live AgentLifecycleChanged reports to the controller timeline once', () => {
    const list = [{ ...controller(), agentLifecycleTimeline: lifecycleTimelineFromSystemMetadata(metadata) }]
    const event = normalizeAgentLifecycleEvent({ ...dto, sessionId: 's3', atUtc: '2026-11-13T03:00:00Z' })!
    applyAgentLifecycleEvent(list, event)
    applyAgentLifecycleEvent(list, event)
    expect(list[0]!.agentLifecycleTimeline!.map(e => e.phase)).toEqual(['stopping', 'started', 'connection_lost', 'stopping'])
    expect(mergeTimelineEntry(undefined, timelineEntryFromEvent(event), 1)).toHaveLength(1)
  })

  it('renders the timeline in the client details panel', () => {
    const wrapper = mount(AgentLifecycleTimeline, { props: { entries: lifecycleTimelineFromSystemMetadata(metadata), state: 'online' } })
    const entries = wrapper.findAll('[data-testid="agent-lifecycle-entry"]')
    expect(entries).toHaveLength(3)
    expect(entries[0]!.text()).toContain('Previous run: Unexpected shutdown: Power loss or hard reset')
    expect(entries[0]!.text()).toContain('down 6 min')
    expect(entries[1]!.text()).toContain('Connection lost (MQTT last will)')
    expect(entries[2]!.text()).toContain('Service restart by operator')
    expect(mount(AgentLifecycleTimeline, { props: { entries: [] } }).text()).toContain('No lifecycle report')
    const card = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/components/controllers/ControllerTelemetryCard.vue'), 'utf-8')
    expect(card).toMatch(/<AgentLifecycleTimeline[\s\S]*?:entries="lifecycleTimeline"/)
    expect(card).toContain('mergeTimelines(lifecycleHistory.entries.value, props.controller.agentLifecycleTimeline)')
  })
})
