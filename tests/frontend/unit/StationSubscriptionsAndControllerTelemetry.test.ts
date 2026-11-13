import { describe, it, expect, beforeEach } from 'vitest'

// A fake hub connection in place of the provider's: records invokes.
const hub = { invokes: [] as Array<[string, unknown]>, state: 'Connected' }
const fakeConnection = {
  get state() { return hub.state },
  async invoke(method: string, ids: unknown) {
    hub.invokes.push([method, ids])
    return method === 'SubscribeStations' ? ids : undefined
  }
}

import { HeimdallSignalRMaintenanceProvider } from '~/services/maintenance/HeimdallSignalRMaintenanceProvider'
import { StationSubscriptionRegistry, subscriptionCalls } from '~/utils/stationSubscriptions'
import { applyTelemetryBroadcast } from '~/utils/controllerTelemetry'

const A = '11111111-1111-4111-8111-111111111111'
const B = '22222222-2222-4222-8222-222222222222'

describe('station subscription plan', () => {
  it('subscribes the union of the asked stations; any fleet holder or nobody keeps it organisation-wide', () => {
    const reg = new StationSubscriptionRegistry()
    expect(reg.plan()).toEqual({ mode: 'fleet' })
    const t1 = reg.acquire([A, 'OP10-not-a-guid', null])
    const t2 = reg.acquire([B.toUpperCase(), A])
    expect(reg.plan()).toEqual({ mode: 'stations', ids: [A, B] })
    const fleet = reg.acquireFleet()
    expect(reg.plan()).toEqual({ mode: 'fleet' })
    reg.release(fleet)
    reg.release(t2)
    expect(reg.plan()).toEqual({ mode: 'stations', ids: [A] })
    reg.release(t1)
    expect(reg.plan()).toEqual({ mode: 'fleet' })
  })

  it('computes the hub calls from what the connection has applied', () => {
    expect(subscriptionCalls(new Set(), { mode: 'stations', ids: [A] })).toEqual([{ method: 'SubscribeStations', ids: [A] }])
    expect(subscriptionCalls(new Set([A]), { mode: 'stations', ids: [B] })).toEqual([
      { method: 'Unsubscribe', ids: [A] },
      { method: 'SubscribeStations', ids: [B] }
    ])
    expect(subscriptionCalls(new Set([A]), { mode: 'fleet' })).toEqual([{ method: 'Unsubscribe', ids: null }])
    expect(subscriptionCalls(new Set(), { mode: 'fleet' })).toEqual([])
  })
})

describe('SignalR provider station subscriptions', () => {
  beforeEach(() => {
    hub.invokes = []
    hub.state = 'Connected'
  })

  const settle = async (provider: any) => { await new Promise(r => setTimeout(r, 0)); await provider.subscriptionSync }
  const connected = () => {
    const provider: any = Object.create(HeimdallSignalRMaintenanceProvider.prototype)
    Object.assign(provider, new (class { stationRegistry = new StationSubscriptionRegistry(); appliedStations = new Set<string>(); subscriptionSync = Promise.resolve(); hubConnection = fakeConnection })())
    return provider
  }

  it('subscribes after connecting, unsubscribes on leave and re-subscribes after a reconnect', async () => {
    const provider = connected()
    const release = provider.subscribeStations([A])
    await settle(provider)
    expect(hub.invokes).toEqual([['SubscribeStations', [A]]])

    // The server forgets subscriptions with the connection: the reconnect applies them again.
    provider.handleReconnected()
    await settle(provider)
    expect(hub.invokes.at(-1)).toEqual(['SubscribeStations', [A]])

    release()
    await settle(provider)
    expect(hub.invokes.at(-1)).toEqual(['Unsubscribe', null])
  })

  it('waits for the connection before invoking', async () => {
    const provider = connected()
    hub.state = 'Connecting'
    provider.subscribeStations([B])
    await settle(provider)
    expect(hub.invokes).toEqual([])
    hub.state = 'Connected'
    provider.syncStationSubscriptions()
    await settle(provider)
    expect(hub.invokes).toEqual([['SubscribeStations', [B]]])
  })

  it('stays organisation-wide while a fleet view holds the telemetry', async () => {
    const provider = connected()
    const fleet = provider.holdFleetTelemetry()
    provider.subscribeStations([A])
    await settle(provider)
    expect(hub.invokes).toEqual([])
    fleet()
    await settle(provider)
    expect(hub.invokes).toEqual([['SubscribeStations', [A]]])
  })
})

describe('controller refresh from TelemetryReceived', () => {
  const controllers = () => [
    { id: 'c-1', name: 'IPC 1', hostname: 'IPC-L01', macAddress: '00-1B-44-11-3A-B7', telemetry: { cpuUsagePercent: 5, isOnline: false } },
    { id: 'c-2', name: 'IPC 2', hostname: 'IPC-L02', macAddress: '00:1B:44:11:3A:B8', machineIdentifier: 'HW-2' }
  ] as any[]

  it('updates last seen, disk and CPU / RAM of the controller with that MAC address', () => {
    const list = controllers()
    const ok = applyTelemetryBroadcast(list, 'IPC-L01', '00:1b:44:11:3a:b7', {
      lastOnline: '2026-11-13T08:00:00Z', freeDiskSpace: { C: 120 }, resourceAverages: { cpuUsageAverage: 42.5, ramUsageAverage: 61 }
    })
    expect(ok).toBe(true)
    expect(list[0]).toMatchObject({ lastOnline: '2026-11-13T08:00:00Z', lastSeen: '2026-11-13T08:00:00Z', telemetry: { cpuUsagePercent: 42.5, ramUsagePercent: 61, diskSpace: { C: 120 }, isOnline: true } })
    expect(list[1].lastOnline).toBeUndefined()
  })

  it('falls back to the machine identifier, then the hostname, and reports unknown controllers', () => {
    const list = controllers()
    expect(applyTelemetryBroadcast(list, 'renamed', 'ff:ff:ff:ff:ff:ff', { machineIdentifier: 'hw-2' })).toBe(true)
    expect(list[1].telemetry.isOnline).toBe(true)
    expect(applyTelemetryBroadcast(list, 'nobody', undefined, {})).toBe(false)
  })
})

describe('single-station stream narrows the hub', () => {
  it('subscribes its station, follows a switch and releases on leave', async () => {
    const { ref, defineComponent, h, nextTick } = await import('vue')
    const { mount } = await import('@vue/test-utils')
    const { setMaintenanceService } = await import('~/services/maintenance')
    const { useTelemetryStream } = await import('~/composables/useTelemetryStream')
    const subscribed: string[][] = []
    const released: string[][] = []
    setMaintenanceService({
      subscribeToEvents: () => () => {},
      subscribeStations: (ids: Iterable<string>) => { const list = [...ids]; subscribed.push(list); return () => released.push(list) }
    } as any)

    const station = ref(A)
    const wrapper = mount(defineComponent({ setup() { useTelemetryStream({ target: () => ({ stationId: station.value }) }); return () => h('div') } }))
    await new Promise(r => setTimeout(r, 0))
    await nextTick()
    expect(subscribed).toEqual([[A]])

    station.value = B
    await nextTick()
    expect(released).toEqual([[A]])
    expect(subscribed.at(-1)).toEqual([B])

    wrapper.unmount()
    await new Promise(r => setTimeout(r, 0))
    expect(released.at(-1)).toEqual([B])
  })
})
