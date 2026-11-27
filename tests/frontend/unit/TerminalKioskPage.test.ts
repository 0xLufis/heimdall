import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createRouter, createMemoryHistory } from 'vue-router'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

/**
 * The kiosk page (pages/terminal/machine/[id].vue) mounted against a stubbed BFF: what an operator sees
 * for real, missing and stale station data, and what the page sends.
 */

// The maintenance hub: tests push station telemetry events into the page's live stream.
const hub = vi.hoisted(() => ({ handlers: [] as Array<(ev: any) => void> }))
vi.mock('~/services/maintenance', () => ({
  getMaintenanceService: () => ({
    subscribeToEvents: (handler: (ev: any) => void) => {
      hub.handlers.push(handler)
      return () => { hub.handlers = hub.handlers.filter(h => h !== handler) }
    },
    subscribeStations: () => () => {}
  })
}))

const STATION_ID = '30303030-3030-4030-8030-303030303030'

function stationResponse(over: Record<string, any> = {}) {
  return {
    machine: {
      id: STATION_ID, name: 'OP70 Press', displayName: 'OP70 Press', customIdentifier: 'LINE9-OP70',
      machineType: null, groupId: null, status: 'active', controllers: [], responsibleTeams: []
    },
    telemetry: null,
    recentTickets: [],
    workstation: { terminalMode: 'TouchscreenKiosk', authenticatedVia: 'WorkstationToken', readOnly: true, workstationId: 'pc-9', workstationHostname: 'IPC-L09-OP70' },
    ...over
  }
}

const telemetry = (over: Record<string, any> = {}) => ({
  state: 'RUNNING', lastDataAt: new Date().toISOString(), cycleTimeMs: null, spindleRpm: null, temperatureC: null,
  vibrationMmS: null, powerKw: null, totalPartsProduced: null, scrapParts: null, oee: null, ...over
})

let fetchMock: ReturnType<typeof vi.fn>
let answer: (url: string, options: any) => Promise<any>

async function openPage(path = '/terminal/machine/LINE9-OP70') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/terminal/machine/:id', component: { render: () => null } }]
  })
  await router.push(path)
  await router.isReady()
  const page = (await import('~/pages/terminal/machine/[id].vue')).default
  const wrapper = mount(page, { global: { plugins: [router] } })
  await flushPromises()
  return { wrapper, router }
}

const tile = (wrapper: Awaited<ReturnType<typeof openPage>>['wrapper'], name: string) =>
  wrapper.get(`[data-testid="terminal-telemetry-${name}"]`).text().replace(/\s+/g, ' ').trim()

function emitStationSample(summary: Record<string, unknown>) {
  for (const handler of hub.handlers) handler({ type: 'StationOscillationReceived', stationName: 'LINE9-OP70', summary: { stationId: STATION_ID, ...summary } })
}

beforeEach(() => {
  hub.handlers = []
  localStorage.clear()
  vi.stubGlobal('definePageMeta', vi.fn())
  vi.stubGlobal('useHead', vi.fn())
  answer = async () => stationResponse()
  fetchMock = vi.fn((url: string, options: any) => answer(url, options))
  vi.stubGlobal('$fetch', fetchMock)
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

/** Fires the page's 4 s poll (only setInterval is faked, so promises still settle). */
async function nextPoll() {
  vi.advanceTimersByTime(4000)
  await flushPromises()
}

const PAGE_SOURCE = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/terminal/machine/[id].vue'), 'utf8')

describe('kiosk page: station telemetry (review terminal-03, terminal-19)', () => {
  it('shows the station\'s real readings, 0 as 0, No data for what it did not report, and no invented tiles', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ cycleTimeMs: 0, spindleRpm: 1200, vibrationMmS: 1.25, totalPartsProduced: 4211, scrapParts: 0 }) })
    const { wrapper } = await openPage()

    expect(tile(wrapper, 'state')).toBe('RUNNING')
    expect(tile(wrapper, 'cycle')).toBe('0 ms')
    expect(tile(wrapper, 'temperature')).toBe('No data')
    expect(tile(wrapper, 'vibration')).toBe('1.25 mm/s')
    expect(tile(wrapper, 'rpm')).toBe('1,200 rpm')
    expect(tile(wrapper, 'parts')).toBe('4,211')
    expect(tile(wrapper, 'scrap')).toBe('Scrap: 0')
    const text = wrapper.text()
    for (const invented of ['1240.5', '44.8', '1.24 ', '4,890', '149.2', 'Hydraulic', 'TwinCAT', 'Nominal: 1200', 'Limit: 65.0', 'ISO 10816', 'Shift Target']) {
      expect(text).not.toContain(invented)
    }
  })

  it('says No data on every tile while the station has no snapshot', async () => {
    const { wrapper } = await openPage()
    for (const name of ['state', 'cycle', 'temperature', 'vibration', 'rpm', 'parts']) expect(tile(wrapper, name)).toBe('No data')
    expect(tile(wrapper, 'freshness')).toBe('No data')
  })

  it('marks STALE and OFFLINE values as the last ones, with their time', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ state: 'STALE', lastDataAt: '2026-11-17T08:05:00Z', cycleTimeMs: 1180.4 }) })
    const { wrapper } = await openPage()
    expect(tile(wrapper, 'state')).toBe('STALE')
    expect(tile(wrapper, 'freshness')).toMatch(/^Last value at 2026-11-17 \d{2}:05$/)
    expect(tile(wrapper, 'cycle')).toBe('1,180.4 ms')
  })

  it('the compact overlay shows the same real values', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ state: 'OFFLINE', lastDataAt: '2026-11-17T08:05:00Z', vibrationMmS: 0 }) })
    const { wrapper } = await openPage('/terminal/machine/LINE9-OP70?overlay=1')
    expect(wrapper.find('[data-testid="terminal-overlay"]').exists()).toBe(true)
    expect(tile(wrapper, 'state')).toBe('OFFLINE')
    expect(tile(wrapper, 'vibration')).toBe('0')
    expect(tile(wrapper, 'cycle')).toBe('No data')
    expect(tile(wrapper, 'freshness')).toMatch(/^Last value at /)
  })

  it('takes a reported 0 and a reported state from the live stream (sessions have no snapshot)', async () => {
    answer = async () => stationResponse({ workstation: { authenticatedVia: 'OperatorSession' } })
    const { wrapper } = await openPage()
    expect(tile(wrapper, 'cycle')).toBe('No data')

    emitStationSample({ cycleTimeMs: 0, vibrationMmS: 0, temperatureC: 38.5, operationalStatus: 'RUNNING' })
    await flushPromises()
    expect(tile(wrapper, 'cycle')).toBe('0 ms')
    expect(tile(wrapper, 'vibration')).toBe('0 mm/s')
    expect(tile(wrapper, 'temperature')).toBe('38.5 °C')
    expect(tile(wrapper, 'state')).toBe('RUNNING')
    // RUNNING (the stream's word for it) is shown as running, not as a warning.
    expect(wrapper.get('[data-testid="terminal-telemetry-state"]').classes()).toContain('text-emerald-400')
  })

  it('a stream sample without a state does not put the stream\'s OFFLINE placeholder over the snapshot\'s state', async () => {
    answer = async () => stationResponse({ telemetry: telemetry({ state: 'RUNNING', cycleTimeMs: 1200 }) })
    const { wrapper } = await openPage()
    emitStationSample({ cycleTimeMs: 1190 })
    await flushPromises()
    expect(tile(wrapper, 'cycle')).toBe('1,190 ms')
    expect(tile(wrapper, 'state')).toBe('RUNNING')
  })
})

describe('kiosk page: no invented status, controller or link (review terminal-04)', () => {
  it('shows an unknown station status as No data and no controller it does not know', async () => {
    answer = async () => stationResponse({ machine: { ...stationResponse().machine, status: null }, workstation: { authenticatedVia: 'WorkstationToken' } })
    const { wrapper } = await openPage()
    expect(wrapper.get('[data-testid="terminal-station-status"]').text()).toBe('Status: No data')
    expect(wrapper.find('[data-testid="terminal-controller-hostname"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('IPC-EDGE-CONTROLLER')
    expect(wrapper.text()).not.toMatch(/Status: Active/)
  })

  it('names the station\'s controller, else the workstation from the station view', async () => {
    let { wrapper } = await openPage()
    expect(wrapper.get('[data-testid="terminal-controller-hostname"]').text()).toBe('IPC-L09-OP70')
    expect(wrapper.get('[data-testid="terminal-station-status"]').text()).toBe('Status: Active')
    answer = async () => stationResponse({ machine: { ...stationResponse().machine, status: 'maintenance', controllers: [{ id: 'c-1', hostname: 'IPC-OP70-MAIN' }] } })
    ;({ wrapper } = await openPage('/terminal/machine/LINE9-OP70?overlay=1'))
    expect(wrapper.get('[data-testid="terminal-station-status"]').text()).toBe('Maintenance')
  })

  it('derives the link indicator from the poll: connecting, ok, lost, ok again', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    let release!: () => void
    answer = () => new Promise(resolve => { release = () => resolve(stationResponse()) })
    const { wrapper } = await openPage()
    expect(wrapper.get('[data-testid="terminal-link"]').text()).toBe('CONNECTING')
    release()
    await flushPromises()
    expect(wrapper.get('[data-testid="terminal-link"]').text()).toBe('LINK OK')

    answer = async () => { throw Object.assign(new Error('502'), { statusCode: 502, statusMessage: 'The Heimdall backend is unavailable.' }) }
    await nextPoll()
    expect(wrapper.get('[data-testid="terminal-link"]').text()).toBe('LINK LOST')
    expect(wrapper.get('[data-testid="terminal-link"]').classes()).toContain('text-red-300')

    answer = async () => stationResponse()
    await nextPoll()
    expect(wrapper.get('[data-testid="terminal-link"]').text()).toBe('LINK OK')
  })

  it('has no literal fallback values or fixed status left in the template', () => {
    // `x || '1240.5'` replaced a 0 or a missing reading with a plausible number.
    expect(PAGE_SOURCE).not.toMatch(/\|\|\s*'?\d[\d.,]*'?\s*\)?\s*(\.toLocaleString\(\))?\s*}}/)
    for (const literal of ["'RUN'", "'Active'", "|| 'active'", 'IPC-EDGE-CONTROLLER', '<span>LINK OK</span>', '400ms Polling']) {
      expect(PAGE_SOURCE).not.toContain(literal)
    }
    expect(PAGE_SOURCE).toContain('setInterval(() => { void fetchTerminalData() }, POLL_INTERVAL_MS)')
    expect(PAGE_SOURCE).toContain("t('kiosk.telemetry.polled', { seconds: POLL_INTERVAL_MS / 1000 })")
  })
})

describe('kiosk page: failed polls are visible (review terminal-13)', () => {
  const failing = (statusCode: number, statusMessage: string) => async () => { throw Object.assign(new Error(String(statusCode)), { statusCode, statusMessage }) }

  it('says how old the shown data is once polls fail, and clears it when they recover', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    answer = async () => stationResponse({ telemetry: telemetry({ cycleTimeMs: 1200 }), recentTickets: [{ id: 't-1', ticketNumber: 'TKT-000042', title: 'Light curtain', status: 'Open', priority: 'High', createdAt: '2026-11-17T08:00:00Z', isOpen: true }] })
    const { wrapper } = await openPage()
    expect(wrapper.find('[data-testid="terminal-connection-lost"]').exists()).toBe(false)

    answer = failing(502, 'The Heimdall backend is unavailable.')
    await nextPoll()
    const banner = wrapper.get('[data-testid="terminal-connection-lost"]').text()
    expect(banner).toMatch(/^Data from \d{2}:\d{2}, connection lost/)
    expect(banner).toContain('The Heimdall backend is unavailable.')
    // The last data stays on screen under the banner; the link says it is lost.
    expect(tile(wrapper, 'cycle')).toBe('1,200 ms')
    expect(wrapper.text()).toContain('TKT-000042')
    expect(wrapper.get('[data-testid="terminal-link"]').text()).toBe('LINK LOST')

    answer = failing(404, 'Machine station with ID or Identifier "LINE9-OP70" was not found.')
    await nextPoll()
    expect(wrapper.get('[data-testid="terminal-connection-lost"]').text()).toContain('was not found')

    answer = async () => stationResponse()
    await nextPoll()
    expect(wrapper.find('[data-testid="terminal-connection-lost"]').exists()).toBe(false)
  })

  it('shows a loading state, not the station panel, until the first answer', async () => {
    answer = () => new Promise(() => {})
    const { wrapper } = await openPage()
    expect(wrapper.find('[data-testid="terminal-loading"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="terminal-telemetry-state"]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('E-STOP / Safety Interlock')
  })

  it('a first load that fails shows the error and no station panel below it', async () => {
    answer = failing(404, 'Machine station with ID or Identifier "LINE9-OP70" was not found.')
    for (const path of ['/terminal/machine/LINE9-OP70', '/terminal/machine/LINE9-OP70?overlay=1']) {
      const { wrapper } = await openPage(path)
      expect(wrapper.get('[data-testid="terminal-load-error"]').text()).toContain('was not found')
      expect(wrapper.find('[data-testid="terminal-telemetry-state"]').exists()).toBe(false)
      expect(wrapper.find('[data-testid="terminal-dispatch"]').exists()).toBe(false)
      expect(wrapper.text()).not.toContain('E-STOP / Safety Interlock')
      wrapper.unmount()
    }
  })
})

describe('kiosk page: the workstation token stays out of URLs (review terminal-05)', () => {
  const TOKEN = 'ws-op70-0123456789abcdef'

  it('sends the token in X-Terminal-Token on every poll and removes it from the page URL once stored', async () => {
    const { router } = await openPage(`/terminal/machine/LINE9-OP70?overlay=0&token=${TOKEN}`)
    const [url, options] = fetchMock.mock.calls[0]!
    expect(url).toBe('/api/terminal/machine/LINE9-OP70')
    expect(options.headers).toEqual({ 'X-Terminal-Token': TOKEN })
    expect(options.query).toBeUndefined()
    expect(localStorage.getItem('terminal_token_LINE9-OP70')).toBe(TOKEN)
    expect(router.currentRoute.value.query).toEqual({ overlay: '0' })
    expect(router.currentRoute.value.fullPath).not.toContain(TOKEN)
  })

  it('uses the stored token after a reload without one in the URL', async () => {
    localStorage.setItem('terminal_token_LINE9-OP70', TOKEN)
    await openPage()
    expect(fetchMock.mock.calls[0]![1].headers).toEqual({ 'X-Terminal-Token': TOKEN })
  })

  it('a paired token goes in the header of the ticket request too, not in its body', async () => {
    const { wrapper } = await openPage(`/terminal/machine/LINE9-OP70?token=${TOKEN}`)
    answer = async (url) => url === '/api/terminal/ticket'
      ? { success: true, ticketId: 't-9', ticketNumber: 'TKT-000099', stationName: 'OP70 Press', priority: 'High' }
      : stationResponse()
    await wrapper.findAll('button').find(b => b.text().includes('Mechanical Jam'))!.trigger('click')
    await wrapper.findAll('button').find(b => b.text().includes('CLICK 2: DISPATCH'))!.trigger('click')
    await flushPromises()
    const [, options] = fetchMock.mock.calls.find(([url]) => url === '/api/terminal/ticket')!
    expect(options.headers).toMatchObject({ 'Content-Type': 'application/json', 'X-Terminal-Token': TOKEN })
    expect(options.body).not.toHaveProperty('token')
  })
})

describe('kiosk page: the ticket names the loaded station (review terminal-10)', () => {
  it('posts the station\'s id as loaded and the key the kiosk was opened with', async () => {
    const { wrapper } = await openPage('/terminal/machine/LINE9-OP70')
    answer = async (url) => url === '/api/terminal/ticket'
      ? { success: true, ticketId: 't-9', ticketNumber: 'TKT-000099', stationName: 'LINE9-OP70', priority: 'High' }
      : stationResponse()
    await wrapper.findAll('button').find(b => b.text().includes('Mechanical Jam'))!.trigger('click')
    await wrapper.findAll('button').find(b => b.text().includes('CLICK 2: DISPATCH'))!.trigger('click')
    await flushPromises()
    const [, options] = fetchMock.mock.calls.find(([url]) => url === '/api/terminal/ticket')!
    expect(options.body).toMatchObject({ stationId: STATION_ID, stationKey: 'LINE9-OP70' })
  })
})

describe('kiosk page: station ids are encoded once (review terminal-21)', () => {
  it('asks the BFF for an identifier with a space, an accent or a slash encoded as one path segment', async () => {
    await openPage('/terminal/machine/PR%C3%89S%2001')
    expect(fetchMock.mock.calls[0]![0]).toBe('/api/terminal/machine/PR%C3%89S%2001')
    fetchMock.mockClear()
    await openPage('/terminal/machine/L1%2FOP10')
    expect(fetchMock.mock.calls[0]![0]).toBe('/api/terminal/machine/L1%2FOP10')
  })
})

describe('kiosk page: one poll at a time, with a timeout, in order (review terminal-12)', () => {
  /** A request that answers only when aborted (as fetch does), like a backend that hangs. */
  const hang = (options: any) => new Promise((_, reject) => {
    options?.signal?.addEventListener('abort', () => reject(Object.assign(new Error('The operation was aborted.'), { name: 'AbortError' })))
  })
  const pollCalls = () => fetchMock.mock.calls.filter(([url]) => String(url).startsWith('/api/terminal/machine/'))

  it('skips timer ticks while a poll is in flight and gives a hung poll up after 10 s', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval', 'setTimeout', 'clearTimeout'] })
    answer = (_url, options) => hang(options)
    const { wrapper } = await openPage()
    expect(pollCalls()).toHaveLength(1)
    expect(pollCalls()[0]![1].signal).toBeInstanceOf(AbortSignal)

    await nextPoll()
    await nextPoll()
    expect(pollCalls()).toHaveLength(1)

    vi.advanceTimersByTime(2000)
    await flushPromises()
    expect(pollCalls()[0]![1].signal.aborted).toBe(true)
    expect(wrapper.get('[data-testid="terminal-load-error"]').text()).toContain('The server did not answer within 10 s.')

    answer = async () => stationResponse()
    await nextPoll()
    expect(pollCalls()).toHaveLength(2)
    expect(wrapper.find('[data-testid="terminal-load-error"]').exists()).toBe(false)
  })

  it('a late answer to an older poll does not overwrite the refresh after a dispatch', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    const ticket = { id: 't-new', ticketNumber: 'TKT-000100', title: 'Feeder jam', status: 'Open', priority: 'High', createdAt: new Date().toISOString(), isOpen: true }
    const { wrapper } = await openPage()

    // A slow poll that ignores the abort and answers late with what the station looked like before.
    let releaseOld!: () => void
    answer = () => new Promise(resolve => { releaseOld = () => resolve(stationResponse()) })
    await nextPoll()

    answer = async (url) => url === '/api/terminal/ticket'
      ? { success: true, ticketId: 't-new', ticketNumber: 'TKT-000100', stationName: 'LINE9-OP70', priority: 'High' }
      : stationResponse({ recentTickets: [ticket] })
    await wrapper.findAll('button').find(b => b.text().includes('Mechanical Jam'))!.trigger('click')
    await wrapper.findAll('button').find(b => b.text().includes('CLICK 2: DISPATCH'))!.trigger('click')
    await flushPromises()
    const rows = () => wrapper.findAll('[data-testid="terminal-ticket-row"]').map(r => r.text())
    expect(rows().join(' ')).toContain('TKT-000100')

    releaseOld()
    await flushPromises()
    expect(rows().join(' ')).toContain('TKT-000100')
  })

  it('aborts the poll in flight when the page goes away', async () => {
    answer = (_url, options) => hang(options)
    const { wrapper } = await openPage()
    const signal: AbortSignal = pollCalls()[0]![1].signal
    expect(signal.aborted).toBe(false)
    wrapper.unmount()
    expect(signal.aborted).toBe(true)
  })
})

describe('kiosk page: the poll is not retried by ofetch (review terminal-11)', () => {
  it('asks the BFF once per tick: retry 0', async () => {
    await openPage()
    expect(fetchMock.mock.calls[0]![1]).toMatchObject({ retry: 0 })
  })
})

describe('kiosk page: blocked site storage (review terminal-18)', () => {
  const TOKEN = 'ws-op70-0123456789abcdef'
  const blockStorage = () => {
    const denied = () => { throw new DOMException('Access is denied for this document.', 'SecurityError') }
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(denied)
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(denied)
  }

  it('still polls when reading the stored token throws', async () => {
    blockStorage()
    const { wrapper } = await openPage()
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(wrapper.find('[data-testid="terminal-telemetry-state"]').exists()).toBe(true)
  })

  it('keeps a URL token it cannot store in the URL, and uses it', async () => {
    blockStorage()
    const { router } = await openPage(`/terminal/machine/LINE9-OP70?token=${TOKEN}`)
    expect(fetchMock.mock.calls[0]![1].headers).toEqual({ 'X-Terminal-Token': TOKEN })
    expect(router.currentRoute.value.query.token).toBe(TOKEN)
  })

  it('pairing goes ahead with the token in memory when storing it throws', async () => {
    answer = async () => { throw Object.assign(new Error('401'), { statusCode: 401, statusMessage: 'Unauthorized' }) }
    const { wrapper } = await openPage()
    blockStorage()
    answer = async () => stationResponse()
    await wrapper.get('#terminal-token-full').setValue(TOKEN)
    await wrapper.findAll('button').find(b => b.text().includes('Authenticate & Bind Station'))!.trigger('click')
    await flushPromises()
    const last = fetchMock.mock.calls.at(-1)!
    expect(last[1].headers).toEqual({ 'X-Terminal-Token': TOKEN })
    expect(wrapper.find('[data-testid="terminal-telemetry-state"]').exists()).toBe(true)
  })
})

describe('kiosk page: a dispatch is sent once, however often it is retried (review terminal-20)', () => {
  const ticketCalls = () => fetchMock.mock.calls.filter(([url]) => url === '/api/terminal/ticket')
  const select = async (wrapper: any, label: string) => wrapper.findAll('button').find((b: any) => b.text().includes(label))!.trigger('click')
  const dispatch = async (wrapper: any) => {
    await wrapper.findAll('button').find((b: any) => b.text().includes('CLICK 2: DISPATCH'))!.trigger('click')
    await flushPromises()
  }

  it('keeps the Idempotency-Key across retries of one dispatch and takes a new one for the next', async () => {
    const { wrapper } = await openPage()
    let fail = true
    answer = async (url) => {
      if (url !== '/api/terminal/ticket') return stationResponse()
      if (fail) throw Object.assign(new Error('504'), { statusCode: 504, statusMessage: 'The Heimdall backend did not answer in time; it may have been created. Check the station\'s ticket list before dispatching again.' })
      return { success: true, ticketId: 't-1', ticketNumber: 'TKT-000101', stationName: 'LINE9-OP70', priority: 'High' }
    }
    await select(wrapper, 'Mechanical Jam')
    await dispatch(wrapper)
    expect(wrapper.text()).toContain('it may have been created. Check the station\'s ticket list before dispatching again.')
    await dispatch(wrapper)
    const [first, second] = ticketCalls().map(([, options]) => options.headers['Idempotency-Key'])
    expect(first).toMatch(/^[0-9a-f-]{36}$/)
    expect(second).toBe(first)

    fail = false
    await dispatch(wrapper)
    expect(ticketCalls()[2]![1].headers['Idempotency-Key']).toBe(first)
    // The next dispatch, and a changed one, are new.
    await select(wrapper, 'Mechanical Jam')
    await dispatch(wrapper)
    expect(ticketCalls()[3]![1].headers['Idempotency-Key']).not.toBe(first)
  })

  it('a repeat the backend is still processing (409) may have created the ticket: no new key, and Active Dispatches is refreshed (kiosk-idempotent-409)', async () => {
    const { wrapper } = await openPage()
    const stationReads = () => fetchMock.mock.calls.filter(([url]) => url === '/api/terminal/machine/LINE9-OP70').length
    let repeat = true
    answer = async (url) => {
      if (url !== '/api/terminal/ticket') return stationResponse()
      if (repeat) {
        throw Object.assign(new Error('409'), {
          statusCode: 409, statusMessage: 'This dispatch was already sent and may have created a ticket. Check Active Dispatches before dispatching again.',
          data: { statusCode: 409, data: { mayHaveBeenCreated: true } }
        })
      }
      return { success: true, ticketId: 't-1', ticketNumber: 'TKT-000101', stationName: 'LINE9-OP70', priority: 'High' }
    }
    await select(wrapper, 'Mechanical Jam')
    const readsBefore = stationReads()
    await dispatch(wrapper)
    expect(wrapper.text()).toContain('This dispatch was already sent and may have created a ticket. Check Active Dispatches before dispatching again.')
    // The station is read again at once, so a ticket the first request created shows in Active Dispatches.
    expect(stationReads()).toBeGreaterThan(readsBefore)
    // The operator retries the same dispatch: the same key, so the backend answers with the first request's ticket.
    repeat = false
    await dispatch(wrapper)
    const keys = ticketCalls().map(([, options]) => options.headers['Idempotency-Key'])
    expect(keys).toHaveLength(2)
    expect(keys[1]).toBe(keys[0])
  })

  it('a refusal stays a failure and refreshes nothing', async () => {
    const { wrapper } = await openPage()
    const stationReads = () => fetchMock.mock.calls.filter(([url]) => url === '/api/terminal/machine/LINE9-OP70').length
    answer = async (url) => {
      if (url !== '/api/terminal/ticket') return stationResponse()
      throw Object.assign(new Error('403'), { statusCode: 403, statusMessage: 'Station not bound to this workstation.', data: { statusCode: 403 } })
    }
    await select(wrapper, 'Mechanical Jam')
    const readsBefore = stationReads()
    await dispatch(wrapper)
    expect(wrapper.text()).toContain('Station not bound to this workstation.')
    expect(stationReads()).toBe(readsBefore)
  })

  it('a changed selection is a new dispatch with a new key', async () => {
    const { wrapper } = await openPage()
    answer = async (url) => {
      if (url !== '/api/terminal/ticket') return stationResponse()
      throw Object.assign(new Error('fetch failed'), { name: 'FetchError' })
    }
    await select(wrapper, 'Mechanical Jam')
    await dispatch(wrapper)
    // No answer at all: the outcome is unknown, the operator is told to check before trying again.
    expect(wrapper.text()).toContain('No answer from the server; the ticket may have been created.')
    await select(wrapper, 'Spindle Overheat')
    await dispatch(wrapper)
    const keys = ticketCalls().map(([, options]) => options.headers['Idempotency-Key'])
    expect(keys[1]).not.toBe(keys[0])
  })
})

describe('kiosk page: active dispatches are the open tickets (review terminal-22)', () => {
  const ticketOf = (id: string, status: string, isOpen: boolean) => ({ id, ticketNumber: id, title: `Ticket ${id}`, status, priority: 'High', createdAt: '2026-11-17T08:00:00Z', isOpen, isLineStop: false, description: '', comments: [] })
  const tickets = [ticketOf('TKT-OPEN-1', 'Open', true), ticketOf('TKT-OPEN-2', 'InProgress', true), ticketOf('TKT-DONE-1', 'Closed', false), ticketOf('TKT-DONE-2', 'Resolved', false)]

  it('counts and lists only open tickets as active, and closed ones as recently closed', async () => {
    answer = async () => stationResponse({ recentTickets: tickets })
    const { wrapper } = await openPage()
    expect(wrapper.get('[data-testid="terminal-active-count"]').text()).toBe('Active Shift Dispatches (2)')
    const rows = wrapper.findAll('[data-testid="terminal-ticket-row"]').map(r => r.text())
    expect(rows.map(r => r.match(/TKT-\w+-\d/)![0])).toEqual(['TKT-OPEN-1', 'TKT-OPEN-2', 'TKT-DONE-1', 'TKT-DONE-2'])
    const list = wrapper.get('[data-testid="terminal-recently-closed"]').element.parentElement!.textContent!
    expect(list.indexOf('Recently closed')).toBeGreaterThan(list.indexOf('TKT-OPEN-2'))
    expect(list.indexOf('Recently closed')).toBeLessThan(list.indexOf('TKT-DONE-1'))
  })

  it('the overlay shows the open tickets only', async () => {
    answer = async () => stationResponse({ recentTickets: tickets })
    const { wrapper } = await openPage('/terminal/machine/LINE9-OP70?overlay=1')
    expect(wrapper.get('[data-testid="terminal-active-count"]').text()).toBe('Active Dispatches (2)')
    expect(wrapper.findAll('[data-testid="terminal-ticket-row"]').map(r => r.text().slice(0, 10))).toEqual(['TKT-OPEN-1', 'TKT-OPEN-2'])
  })

  it('says there are no active tickets when only closed ones are listed', async () => {
    answer = async () => stationResponse({ recentTickets: [ticketOf('TKT-DONE-1', 'Closed', false)] })
    const { wrapper } = await openPage()
    expect(wrapper.text()).toContain('No active tickets for this station.')
    expect(wrapper.get('[data-testid="terminal-active-count"]').text()).toBe('Active Shift Dispatches (0)')
    expect(wrapper.find('[data-testid="terminal-recently-closed"]').exists()).toBe(true)
  })
})
