import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount } from '@vue/test-utils'
import { ref, computed } from 'vue'
import RemoteQuickViewModal from '../../../src/frontend/web/app/components/controllers/RemoteQuickViewModal.vue'

// Mock useAuthSession
const mockCurrentRole = ref('engineer')

// Mock ResizeObserver for JSDOM
if (typeof global !== 'undefined' && !global.ResizeObserver) {
  global.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  } as any
}
vi.mock('../../../src/frontend/web/app/composables/useAuthSession', () => {
  return {
    useAuthSession: () => {
      const userRole = computed(() => mockCurrentRole.value)
      const canExecuteRemote = computed(() => ['system_admin', 'engineering_admin', 'lead_engineer', 'engineer'].includes(userRole.value))
      const canManageEndpoints = computed(() => ['system_admin', 'engineering_admin', 'lead_engineer', 'engineer'].includes(userRole.value))
      const canAdministerSystem = computed(() => userRole.value === 'system_admin')
      return {
        userRole,
        canExecuteRemote,
        canManageEndpoints,
        canAdministerSystem
      }
    }
  }
})

// Mock @novnc/novnc. `rfbBehaviour.next`: what the next server does after the WebSocket opens: connect at
// once, ask for credentials of the given types (then connect once they are sent), or never answer.
const rfbBehaviour: { next: 'connect' | 'stall' | string[] } = { next: 'connect' }
const rfbInstances: MockRFB[] = []
class MockRFB {
  target: any
  url: string
  options: any
  scaleViewport = false
  resizeSession = false
  clipViewport = false
  viewOnly = false
  focusOnClick = false
  listeners: Record<string, Function[]> = {}
  credentials: any = null

  constructor(target: any, url: string, options: any) {
    this.target = target
    this.url = url
    this.options = options
    rfbInstances.push(this)
    const behaviour = rfbBehaviour.next
    setTimeout(() => {
      if (behaviour === 'stall') return
      if (Array.isArray(behaviour)) {
        this.dispatchEvent('credentialsrequired', { detail: { types: behaviour } })
        return
      }
      this.dispatchEvent('connect', {})
      this.dispatchEvent('desktopname', { detail: { name: 'Windows 10 LTSC Test Node' } })
    }, 10)
  }

  sendCredentials = vi.fn((credentials: any) => {
    this.credentials = credentials
    setTimeout(() => this.dispatchEvent('connect', {}), 5)
  })

  addEventListener(event: string, callback: Function) {
    if (!this.listeners[event]) this.listeners[event] = []
    this.listeners[event].push(callback)
  }

  dispatchEvent(event: string, data: any) {
    if (this.listeners[event]) {
      this.listeners[event].forEach(cb => cb(data))
    }
  }

  sendCtrlAltDel = vi.fn()
  disconnect = vi.fn(() => {
    this.dispatchEvent('disconnect', { detail: { clean: true } })
  })
}

const rfbUrls: string[] = []
// `held`: createRfbClient waits (like a slow first download of the noVNC chunk) until released.
const rfbGate = { held: false, waiting: [] as Array<() => void> }
vi.mock('../../../src/frontend/web/app/composables/useRfbClient', () => {
  return {
    createRfbClient: async (target: any, url: string, options: any) => {
      rfbUrls.push(url)
      if (rfbGate.held) await new Promise<void>(resolve => rfbGate.waiting.push(resolve))
      return new MockRFB(target, url, options)
    }
  }
})

// Remote-access links per controller id, as the backend would resolve them.
const remoteAccessByController: Record<string, any> = {
  'ctrl-win-01': { controllerId: 'ctrl-win-01', hostname: 'DOCKERW-MHBLVEM', ipAddress: '127.0.0.1', vnc: { host: null, port: 8006, path: 'websockify', secure: false } },
  'ctrl-win-02': { controllerId: 'ctrl-win-02', hostname: 'IPC-L02', ipAddress: '10.42.2.11', vnc: { host: '10.42.2.11', port: 6080, path: 'vnc/ws', secure: false } },
  'ctrl-unlinked': { controllerId: 'ctrl-unlinked', hostname: 'IPC-BARE', ipAddress: '10.42.9.9', vnc: null }
}
const fetchMock = vi.fn(async (url: string, opts?: any) => {
  const match = /ClientPc\/([^/]+)\/remote-access(\/vnc)?$/.exec(url)
  if (!match) throw new Error(`unexpected request ${url}`)
  const id = decodeURIComponent(match[1])
  if (match[2] && opts?.method === 'PUT') {
    remoteAccessByController[id] = { ...remoteAccessByController[id], controllerId: id, vnc: opts.body }
  }
  const found = remoteAccessByController[id]
  if (!found) throw Object.assign(new Error('Not Found'), { statusCode: 404 })
  return found
})
vi.stubGlobal('$fetch', fetchMock)

const modalStubs = {
  Dialog: { template: '<div><slot /></div>' },
  DialogContent: { template: '<div><slot /></div>' },
  DialogTitle: { template: '<div><slot /></div>' },
  DialogDescription: { template: '<div><slot /></div>' },
  Badge: { template: '<span><slot /></span>' },
  Button: { template: '<button><slot /></button>' },
  RbacButton: { template: '<button><slot /></button>' },
  RbacTooltip: { template: '<div><slot /></div>' }
}

describe('RemoteQuickViewModal.vue Component Test Suite', () => {
  const mockController = {
    id: 'ctrl-win-01',
    name: 'DOCKERW-MHBLVEM',
    hostname: 'DOCKERW-MHBLVEM',
    ipAddress: '127.0.0.1',
    macAddress: '02:BF:66:2E:EC:DD',
    isOnline: true,
    osVersion: 'Microsoft Windows 10 Enterprise LTSC'
  }

  // The mocked viewer connects asynchronously; wait for the outcome instead of sleeping a fixed
  // 50 ms, which missed it on a busy machine.
  const settle = { timeout: 5000, interval: 20 }

  beforeEach(() => {
    mockCurrentRole.value = 'engineer'
    rfbUrls.length = 0
    rfbInstances.length = 0
    rfbBehaviour.next = 'connect'
    rfbGate.held = false
    rfbGate.waiting.length = 0
    vi.stubGlobal('$fetch', fetchMock)
  })

  it('drops a client created after the dialog closed during the noVNC download', async () => {
    rfbGate.held = true
    const wrapper = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
    await vi.waitFor(() => expect(rfbGate.waiting).toHaveLength(1), settle)
    await wrapper.setProps({ open: false })
    rfbGate.waiting.splice(0).forEach(release => release())
    await vi.waitFor(() => expect(rfbInstances).toHaveLength(1), settle)
    await vi.waitFor(() => expect(rfbInstances[0]!.disconnect).toHaveBeenCalled(), settle)
    await new Promise(r => setTimeout(r, 30))
    expect(wrapper.text()).not.toContain('RFB 3.8 Connected')
  })

  it('keeps only the latest of two overlapping connects', async () => {
    const wrapper = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
    await vi.waitFor(() => expect(wrapper.text()).toContain('RFB 3.8 Connected'), settle)
    rfbGate.held = true
    const reconnect = wrapper.findAll('button').find(b => b.attributes('title') === 'Reconnect / Refresh Stream')!
    await reconnect.trigger('click')
    await reconnect.trigger('click')
    await vi.waitFor(() => expect(rfbGate.waiting).toHaveLength(2), settle)
    rfbGate.waiting.splice(0).forEach(release => release())
    await vi.waitFor(() => expect(rfbInstances).toHaveLength(3), settle)
    // The first session was closed by the reconnect; of the two new clients only the second is kept.
    expect(rfbInstances[0]!.disconnect).toHaveBeenCalled()
    expect(rfbInstances[1]!.disconnect).toHaveBeenCalled()
    expect(rfbInstances[2]!.disconnect).not.toHaveBeenCalled()
    await vi.waitFor(() => expect(wrapper.text()).toContain('RFB 3.8 Connected'), settle)
  })

  it('asks for the VNC password the server requires, sends it and does not keep it', async () => {
    rfbBehaviour.next = ['password']
    const wrapper = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
    await vi.waitFor(() => expect(wrapper.find('[data-test="vnc-password"]').exists()).toBe(true), settle)
    expect(wrapper.find('[data-test="vnc-username"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Waiting for VNC credentials')
    await wrapper.find('[data-test="vnc-password"]').setValue('s3cret')
    await wrapper.find('[data-test="vnc-credentials"]').trigger('submit')
    expect(rfbInstances[0]!.sendCredentials).toHaveBeenCalledWith({ password: 's3cret' })
    await vi.waitFor(() => expect(wrapper.text()).toContain('RFB 3.8 Connected'), settle)
    expect(wrapper.find('[data-test="vnc-password"]').exists()).toBe(false)
    expect((wrapper.vm as any).vncPassword).toBe('')
  })

  it('asks for a user name too when the security type needs one; cancelling ends the attempt', async () => {
    rfbBehaviour.next = ['username', 'password']
    const wrapper = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
    await vi.waitFor(() => expect(wrapper.find('[data-test="vnc-username"]').exists()).toBe(true), settle)
    expect(wrapper.find('[data-test="vnc-password"]').exists()).toBe(true)
    await wrapper.find('[data-test="vnc-credentials-cancel"]').trigger('click')
    expect(rfbInstances[0]!.disconnect).toHaveBeenCalled()
    expect(wrapper.text()).toContain('needs credentials; none were sent')
  })

  it('reports a handshake that stalls instead of showing "Connecting" forever', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    try {
      rfbBehaviour.next = 'stall'
      const wrapper = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
      await vi.waitFor(() => expect(rfbInstances).toHaveLength(1), settle)
      expect(wrapper.text()).toContain('Connecting to RFB 3.8 WebSocket...')
      await vi.advanceTimersByTimeAsync(20_000)
      expect(wrapper.text()).toContain('did not complete the connection within 20 s')
      expect(rfbInstances[0]!.disconnect).toHaveBeenCalled()
    } finally {
      vi.useRealTimers()
    }
  })

  it('connects to the endpoint linked to the opened controller, not a shared default', async () => {
    const wrapper = mount(RemoteQuickViewModal, {
      props: { controller: mockController as any, open: true },
      global: { stubs: modalStubs }
    })
    await vi.waitFor(() => expect(rfbUrls).toEqual([`ws://${window.location.hostname}:8006/websockify`]), settle)

    // Same dialog, different controller: its own link is resolved and the first session is dropped.
    await wrapper.setProps({ controller: { ...mockController, id: 'ctrl-win-02', name: 'IPC-L02', hostname: 'IPC-L02', ipAddress: '10.42.2.11' } as any })
    await vi.waitFor(() => expect(rfbUrls).toEqual([`ws://${window.location.hostname}:8006/websockify`, 'ws://10.42.2.11:6080/vnc/ws']), settle)
    expect(wrapper.text()).toContain('10.42.2.11:6080/vnc/ws')
  })

  it('uses the BFF relay when the page\'s runtime config says the gateway is on (set at run time by the server)', async () => {
    vi.stubGlobal('useRuntimeConfig', () => ({ public: { remoteDesktopGateway: true } }))
    try {
      mount(RemoteQuickViewModal, {
        props: { controller: { ...mockController, id: 'ctrl-win-02', name: 'IPC-L02', hostname: 'IPC-L02', ipAddress: '10.42.2.11' } as any, open: true },
        global: { stubs: modalStubs }
      })
      await vi.waitFor(() => expect(rfbUrls).toEqual([`ws://${window.location.host}/api/remote-desktop/ctrl-win-02`]), settle)
    } finally {
      vi.unstubAllGlobals()
      vi.stubGlobal('$fetch', fetchMock)
    }
  })

  it('does not open any session for a controller without a linked endpoint', async () => {
    const wrapper = mount(RemoteQuickViewModal, {
      props: { controller: { ...mockController, id: 'ctrl-unlinked', name: 'IPC-BARE', hostname: 'IPC-BARE', ipAddress: '10.42.9.9' } as any, open: true },
      global: { stubs: modalStubs }
    })
    await vi.waitFor(() => expect(wrapper.text()).toContain('No remote desktop linked to IPC-BARE'), settle)

    expect(rfbUrls).toEqual([])
    expect(wrapper.text()).not.toContain('RFB 3.8 Connected')
  })

  it('reports an unresolvable link instead of falling back to another machine', async () => {
    const wrapper = mount(RemoteQuickViewModal, {
      props: { controller: { ...mockController, id: 'ctrl-missing' } as any, open: true },
      global: { stubs: modalStubs }
    })
    await vi.waitFor(() => expect(wrapper.text()).toContain('Remote access link unavailable'), settle)

    expect(rfbUrls).toEqual([])
  })

  it('renders modal header with controller details when open is true', () => {
    const wrapper = mount(RemoteQuickViewModal, {
      props: {
        controller: mockController as any,
        open: true
      },
      global: {
        stubs: {
          Dialog: { template: '<div><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<div><slot /></div>' },
          DialogDescription: { template: '<div><slot /></div>' },
          Badge: { template: '<span><slot /></span>' },
          Button: { template: '<button><slot /></button>' },
          RbacButton: { template: '<button><slot /></button>' },
          RbacTooltip: { template: '<div><slot /></div>' }
        }
      }
    })

    expect(wrapper.text()).toContain('DOCKERW-MHBLVEM')
    expect(wrapper.text()).toContain('127.0.0.1')
    expect(wrapper.text()).toContain('Online')
    expect(wrapper.text()).toContain('HTML5 VNC')
    expect(wrapper.text()).toContain('DameWare MRC')
    expect(wrapper.text()).toContain('RDP')
  })

  it('connects live to the Windows Docker node (port 8006, path websockify)', async () => {
    const wrapper = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
    await vi.waitFor(() => expect(wrapper.text()).toContain('RFB 3.8 Connected'), settle)
    expect(wrapper.text()).toContain('Ctrl+Alt+Del')
  })

  it('invents nothing: no simulated viewport, no unchecked service state, no made-up OS or audit (CONTRIBUTING: never invent data)', async () => {
    const wrapper = mount(RemoteQuickViewModal, {
      props: { controller: { ...mockController, osVersion: undefined } as any, open: true },
      global: { stubs: modalStubs }
    })
    await vi.waitFor(() => expect(wrapper.text()).toContain('RFB 3.8 Connected'), settle)
    expect(wrapper.text()).not.toMatch(/Simulat|TwinCAT|IO Link Master|Real-Time Latency/)
    expect(wrapper.find('canvas').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('cryptographically audited')
    // Direct mode: Heimdall does not record the session, and says so.
    expect(wrapper.find('[data-test="remote-session-logging"]').text()).toContain('Heimdall does not record these sessions')

    await wrapper.findAll('button').find(b => b.text().includes('DameWare MRC'))!.trigger('click')
    expect(wrapper.text()).not.toContain('Listening')
    expect(wrapper.find('[data-test="dameware-port"]').text()).toContain('not checked')

    await wrapper.findAll('button').find(b => b.text() === 'RDP')!.trigger('click')
    expect(wrapper.text()).not.toContain('Windows 10 Enterprise LTSC')
    expect(wrapper.text()).toContain('No data')
  })

  it('states what applies without RemoteExecution: read-only page setting (direct) or a refusal (gateway)', async () => {
    mockCurrentRole.value = 'technician'
    const direct = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
    const note = direct.find('[data-test="remote-permission-note"]').text()
    expect(note).toContain('RemoteExecution')
    expect(note).toContain('decided by its VNC server and the network, not by Heimdall')
    expect(note).not.toMatch(/Technician|audit mode/)
    await vi.waitFor(() => expect(rfbInstances).toHaveLength(1), settle)
    expect(rfbInstances[0]!.viewOnly).toBe(true)

    vi.stubGlobal('useRuntimeConfig', () => ({ public: { remoteDesktopGateway: true } }))
    try {
      const viaGateway = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
      expect(viaGateway.find('[data-test="remote-permission-note"]').text()).toContain('the gateway refuses the session')
      expect(viaGateway.find('[data-test="remote-session-logging"]').text()).toContain('logs who opened and closed each one')
    } finally {
      vi.unstubAllGlobals()
      vi.stubGlobal('$fetch', fetchMock)
    }
  })

  it('renders DameWare and RDP tabs accurately', async () => {
    const wrapper = mount(RemoteQuickViewModal, {
      props: {
        controller: mockController as any,
        open: true
      },
      global: {
        stubs: {
          Dialog: { template: '<div><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<div><slot /></div>' },
          DialogDescription: { template: '<div><slot /></div>' },
          Badge: { template: '<span><slot /></span>' },
          Button: { template: '<button><slot /></button>' },
          RbacButton: { template: '<button><slot /></button>' },
          RbacTooltip: { template: '<div><slot /></div>' }
        }
      }
    })

    // Switch to DameWare
    const damewareTab = wrapper.findAll('button').find(b => b.text().includes('DameWare MRC'))
    expect(damewareTab).toBeDefined()
    await damewareTab?.trigger('click')

    expect(wrapper.text()).toContain('dwmrc://127.0.0.1?port=6129&use_cur_creds=1')
    expect(wrapper.text()).toContain('Launch DameWare Client')

    // Switch to RDP
    const rdpTab = wrapper.findAll('button').find(b => b.text().includes('RDP'))
    expect(rdpTab).toBeDefined()
    await rdpTab?.trigger('click')

    expect(wrapper.text()).toContain('127.0.0.1:3389')
    expect(wrapper.text()).toContain('Download .RDP Profile')
  })

  it('builds no DameWare link or .rdp file from an injected agent address', async () => {
    const injected = '10.1.2.3\ndrivestoredirect:s:*\nfull address:s:rdp.attacker.example'
    const createObjectURL = vi.fn(() => 'blob:x')
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL, revokeObjectURL: vi.fn() }))
    const wrapper = mount(RemoteQuickViewModal, {
      props: { controller: { ...mockController, ipAddress: injected } as any, open: true },
      global: { stubs: modalStubs }
    })
    await wrapper.findAll('button').find(b => b.text().includes('DameWare MRC'))!.trigger('click')
    expect(wrapper.find('[data-test="unusable-address"]').exists()).toBe(true)
    // (The tab's description names the scheme; no link with a host is shown.)
    expect(wrapper.text()).not.toMatch(/dwmrc:\/\/[\w[]/)
    expect(wrapper.findAll('button').find(b => b.text().includes('Launch DameWare Client'))!.attributes('disabled')).toBeDefined()

    await wrapper.findAll('button').find(b => b.text() === 'RDP')!.trigger('click')
    expect(wrapper.text()).toContain('no usable address')
    const download = wrapper.findAll('button').find(b => b.text().includes('Download .RDP Profile'))!
    expect(download.attributes('disabled')).toBeDefined()
    ;(wrapper.vm as any).handleDownloadRdp()
    expect(createObjectURL).not.toHaveBeenCalled()
    vi.unstubAllGlobals()
    vi.stubGlobal('$fetch', fetchMock)
  })

  it('supports fullscreen toggle and renders mobile responsive indicator', async () => {
    const wrapper = mount(RemoteQuickViewModal, {
      props: {
        controller: mockController as any,
        open: true
      },
      global: {
        stubs: {
          Dialog: { template: '<div><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<div><slot /></div>' },
          DialogDescription: { template: '<div><slot /></div>' },
          Badge: { template: '<span><slot /></span>' },
          Button: { template: '<button><slot /></button>' },
          RbacButton: { template: '<button><slot /></button>' },
          RbacTooltip: { template: '<div><slot /></div>' }
        }
      }
    })

    // Verify mobile touch optimization banner exists
    expect(wrapper.text()).toContain('Mobile Touch Optimized')

    // Find fullscreen button by title
    const fullscreenBtn = wrapper.findAll('button').find(b => b.attributes('title')?.includes('Fullscreen'))
    expect(fullscreenBtn).toBeDefined()
    await fullscreenBtn?.trigger('click')

    // Fullscreen state active
    expect(wrapper.html()).toContain('Exit Fullscreen')
  })

  // Y1 c9df8ee3: a client PC without an organisation answers 403 to remote-access unless the caller is a system
  // administrator (follow-up remote-orgless-403).
  describe('a client PC without an organisation', () => {
    const HINT = 'Only system administrators can control a client PC that has no organisation. Assign it to an organisation first.'
    const remoteAccessCalls = () => fetchMock.mock.calls.filter(([url]) => String(url).includes('/remote-access')).length

    it('is not opened for anyone else: the hint instead of a request that would be refused', async () => {
      fetchMock.mockClear()
      const wrapper = mount(RemoteQuickViewModal, { props: { controller: { ...mockController, organizationId: null } as any, open: true }, global: { stubs: modalStubs } })
      await vi.waitFor(() => expect(wrapper.find('[data-test="remote-organizationless-note"]').exists()).toBe(true), settle)
      expect(wrapper.find('[data-test="remote-organizationless-note"]').text()).toBe(HINT)
      await new Promise(r => setTimeout(r, 30))
      expect(remoteAccessCalls()).toBe(0)
      expect(rfbUrls).toHaveLength(0)
      expect(wrapper.findAll('button').some(b => b.text() === 'Retry')).toBe(false)
    })

    it('is opened for a system administrator', async () => {
      mockCurrentRole.value = 'system_admin'
      const wrapper = mount(RemoteQuickViewModal, { props: { controller: { ...mockController, organizationId: null } as any, open: true }, global: { stubs: modalStubs } })
      await vi.waitFor(() => expect(wrapper.text()).toContain('RFB 3.8 Connected'), settle)
      expect(wrapper.find('[data-test="remote-organizationless-note"]').exists()).toBe(false)
    })

    it('explains the backend\'s 403 when the organisation was not known up front', async () => {
      vi.stubGlobal('$fetch', vi.fn(async () => {
        throw Object.assign(new Error('Forbidden'), {
          statusCode: 403,
          data: { code: 3003, codeName: 'AccessDenied', message: 'Only system administrators open remote sessions to, or run commands on, a client PC without an organisation. Assign it to an organisation first.' }
        })
      }))
      const wrapper = mount(RemoteQuickViewModal, { props: { controller: mockController as any, open: true }, global: { stubs: modalStubs } })
      await vi.waitFor(() => expect(wrapper.text()).toContain('Remote access link unavailable'), settle)
      expect(wrapper.text()).toContain(HINT)
      expect(wrapper.find('[data-test="remote-organizationless-note"]').exists()).toBe(true)
      expect(wrapper.findAll('button').some(b => b.text() === 'Retry')).toBe(false)
      expect(rfbUrls).toHaveLength(0)
    })

    it('keeps a generic 403 generic for a PC with an organisation', async () => {
      vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('Forbidden'), { statusCode: 403, data: {} }) }))
      const wrapper = mount(RemoteQuickViewModal, { props: { controller: { ...mockController, organizationId: 'org-a' } as any, open: true }, global: { stubs: modalStubs } })
      await vi.waitFor(() => expect(wrapper.text()).toContain('Remote access link unavailable'), settle)
      expect(wrapper.text()).not.toContain(HINT)
      expect(wrapper.findAll('button').some(b => b.text() === 'Retry')).toBe(true)
    })
  })
})
