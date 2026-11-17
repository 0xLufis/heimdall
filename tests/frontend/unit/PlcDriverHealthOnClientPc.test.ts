import { describe, it, expect, vi, afterEach } from 'vitest'
import { mount } from '@vue/test-utils'
import { ref } from 'vue'
import { plcDriversFromSystemMetadata, plcDriverTone } from '~/utils/plcDrivers'
import PlcDriverHealthPanel from '../../../src/frontend/web/app/components/controllers/PlcDriverHealthPanel.vue'
import ControllerTelemetryCard from '../../../src/frontend/web/app/components/controllers/ControllerTelemetryCard.vue'

// The edge agent reports its PLC drivers' health (PlcDriverHealth, PascalCase) in the industrial-OT
// component; the backend keeps it as system_metadata.PlcDrivers of the client PC.

const now = Date.now()
const iso = (msAgo: number) => new Date(now - msAgo).toISOString()

const ADS = {
  Name: 'line1-ads', Kind: 'Ads', Endpoint: '5.80.201.232.1.1:851', State: 'Connected', Connected: true,
  LastConnectedAt: iso(3_600_000), LastReadAt: iso(2_000), LastPublishedAt: iso(2_000),
  ReadCount: 1200, ErrorCount: 0, ReconnectCount: 1, PublishCount: 600, LastError: null, LastErrorAt: null,
  Detail: 'ADS state Run', PointsConfigured: 12, PointsGood: 12
}
const OPC = {
  Name: 'press-opcua', Kind: 'OpcUa', Endpoint: 'opc.tcp://10.0.0.5:4840', State: 'Reconnecting', Connected: false,
  LastConnectedAt: null, LastReadAt: iso(7_200_000), LastPublishedAt: null,
  ReadCount: 40, ErrorCount: 17, ReconnectCount: 9, PublishCount: 0, LastError: 'BadSecureChannelClosed', LastErrorAt: iso(30_000),
  Detail: null, PointsConfigured: 4, PointsGood: 0
}

describe('plcDriversFromSystemMetadata', () => {
  it('reads the agent\'s PascalCase records (and camelCase)', () => {
    const [ads, opc] = plcDriversFromSystemMetadata({ PlcDrivers: [ADS, OPC], CPU: 'x' })
    expect(ads).toMatchObject({ name: 'line1-ads', kind: 'Ads', state: 'Connected', connected: true, readCount: 1200, pointsGood: 12, detail: 'ADS state Run' })
    expect(opc).toMatchObject({ state: 'Reconnecting', connected: false, errorCount: 17, lastError: 'BadSecureChannelClosed', lastPublishedAt: null })
    expect(plcDriversFromSystemMetadata({ plcDrivers: [{ name: 'm', state: 'Connecting' }] })[0]).toMatchObject({ name: 'm', state: 'Connecting', errorCount: 0 })
  })

  it('is empty without drivers or metadata', () => {
    expect(plcDriversFromSystemMetadata(undefined)).toEqual([])
    expect(plcDriversFromSystemMetadata({ PlcDrivers: 'nope' })).toEqual([])
  })

  it('grades a driver: all points good, some bad, reconnecting, stopped with errors', () => {
    const [ads, opc] = plcDriversFromSystemMetadata({ PlcDrivers: [ADS, OPC] })
    expect(plcDriverTone(ads!)).toBe('success')
    expect(plcDriverTone({ ...ads!, pointsGood: 10 })).toBe('warning')
    expect(plcDriverTone(opc!)).toBe('error')
    expect(plcDriverTone({ ...opc!, state: 'Stopped' })).toBe('error')
    expect(plcDriverTone({ ...opc!, state: 'Stopped', errorCount: 0 })).toBe('neutral')
  })
})

describe('PlcDriverHealthPanel', () => {
  it('shows per-driver state, last read / publish, counters and the last error', () => {
    const wrapper = mount(PlcDriverHealthPanel, { props: { systemMetadata: { PlcDrivers: [ADS, OPC] } } })
    const cards = wrapper.findAll('[data-testid="plc-driver"]')
    expect(cards).toHaveLength(2)
    expect(cards[0]!.text()).toContain('line1-ads')
    expect(cards[0]!.text()).toContain('5.80.201.232.1.1:851')
    expect(cards[0]!.text()).toContain('Last read just now')
    expect(cards[0]!.text()).toContain('12/12 good')
    expect(cards[0]!.text()).toContain('ADS state Run')
    expect(cards[0]!.find('[data-testid="plc-driver-last-error"]').exists()).toBe(false)
    expect(cards[1]!.get('[data-testid="plc-driver-state"]').text()).toBe('Reconnecting')
    expect(cards[1]!.text()).toContain('Last publish never')
    expect(cards[1]!.get('[data-testid="plc-driver-errors"]').text()).toBe('17')
    expect(cards[1]!.get('[data-testid="plc-driver-last-error"]').text()).toContain('BadSecureChannelClosed')
  })

  it('renders nothing without PLC drivers', () => {
    const wrapper = mount(PlcDriverHealthPanel, { props: { systemMetadata: { CPU: 'x' } } })
    expect(wrapper.find('[data-testid="plc-driver-health"]').exists()).toBe(false)
  })
})

describe('client PC view', () => {
  const stubs = { NuxtLink: { props: ['to'], template: '<a><slot /></a>' }, AgentCrashReportsPanel: true, AgentLifecycleTimeline: true }

  it('shows the PLC drivers in the controller card, not as a raw JSON property', () => {
    vi.stubGlobal('$fetch', vi.fn(async () => ({ entries: [], hasMore: false })))
    // The card names the PC's organisation (useOrganizationNames keeps the list in useState).
    vi.stubGlobal('useState', (_key: string, init?: () => unknown) => ref(init ? init() : undefined))
    const wrapper = mount(ControllerTelemetryCard, {
      props: { controller: { id: 'ipc-a', name: 'IPC-A', hostname: 'ipc-a', macAddress: '02:00:00:00:00:0A', telemetry: { isOnline: true }, systemMetadata: { PlcDrivers: [ADS], OsVersion: 'Win10' } } as any },
      global: { stubs }
    })
    expect(wrapper.find('[data-testid="plc-driver-health"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('Win10')
    expect(wrapper.text()).not.toContain('"Name":"line1-ads"')
  })

  afterEach(() => vi.unstubAllGlobals())
})

describe('useControllers keeps the agent report', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('passes systemMetadata and freeDiskSpace of GET ClientPc through to the controller', async () => {
    const states = new Map<string, any>()
    vi.stubGlobal('useState', (key: string, init: () => unknown) => {
      if (!states.has(key)) states.set(key, ref(init()))
      return states.get(key)
    })
    vi.stubGlobal('$fetch', vi.fn(async () => [{
      id: 'ipc-a', hostname: 'ipc-a', macAddress: 'm', lastSeen: new Date().toISOString(),
      systemMetadata: { PlcDrivers: [ADS], IPAddress: '10.0.0.9' },
      freeDiskSpace: { totalFreeGB: 12 }
    }]))
    const { useControllers } = await import('../../../src/frontend/web/app/composables/useControllers')
    const { controllers, fetchControllers } = useControllers()
    await fetchControllers()
    expect(controllers.value[0]).toMatchObject({ ipAddress: '10.0.0.9', freeDiskSpace: { totalFreeGB: 12 } })
    expect(plcDriversFromSystemMetadata(controllers.value[0]!.systemMetadata)).toHaveLength(1)
  })
})
