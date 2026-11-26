import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { connectivityBanner, isChunkLoadError, PAGE_UNAVAILABLE_OFFLINE, type ConnectivityInput } from '~/utils/connectivity'

/**
 * UI review r10, B6 "offline for 20 s": nothing told the user, a row click did nothing, and back online nothing
 * refreshed. One banner in the dashboard layout, a refresh on reconnect, and a message for a page that cannot open.
 */
const base: ConnectivityInput = {
  online: true, live: 'connected', offlineSince: null, reconnectedAt: null, refreshed: false, unavailablePath: null, liveWasConnected: true
}

describe('connectivityBanner', () => {
  it('nothing while online and live', () => {
    expect(connectivityBanner(base)).toBeNull()
  })
  it('offline: says so, since when, and that changes cannot be saved', () => {
    const at = new Date(2026, 10, 26, 11, 16).toISOString()
    const b = connectivityBanner({ ...base, online: false, offlineSince: at })!
    expect(b.tone).toBe('offline')
    expect(b.text).toBe('Offline – showing data from 11:16. Changes cannot be saved until the connection is back.')
  })
  it('offline navigation to a page that is not loaded: explains it', () => {
    expect(connectivityBanner({ ...base, online: false, unavailablePath: '/dashboard/tickets/1' })!.text).toContain(PAGE_UNAVAILABLE_OFFLINE)
  })
  it('back online: refreshed, or a reload offer when the page has no refresh', () => {
    const at = new Date().toISOString()
    expect(connectivityBanner({ ...base, reconnectedAt: at, refreshed: true })).toEqual({ tone: 'ok', text: 'Reconnected – refreshed.', offerReload: false })
    expect(connectivityBanner({ ...base, reconnectedAt: at, refreshed: false })!.offerReload).toBe(true)
  })
  it('live connection interrupted only after it was up', () => {
    expect(connectivityBanner({ ...base, live: 'reconnecting' })!.text).toBe('Live updates interrupted – reconnecting…')
    expect(connectivityBanner({ ...base, live: 'disconnected', liveWasConnected: false })).toBeNull()
  })
  it('recognises a lazy page chunk that failed to load', () => {
    expect(isChunkLoadError(new TypeError('Failed to fetch dynamically imported module: http://x/_nuxt/pages/tickets/[id].vue'))).toBe(true)
    expect(isChunkLoadError(new Error('404'))).toBe(false)
  })
})

describe('connectivity state and banner', () => {
  beforeEach(() => { vi.resetModules() })

  it('offline shows the banner, online runs the page refresh and says "refreshed"', async () => {
    const conn = await import('~/composables/useConnectivity')
    const refresh = vi.fn(async () => {})
    const off = conn.onReconnectRefresh(refresh)
    const { default: ConnectivityBanner } = await import('~/components/layout/ConnectivityBanner.vue')
    const w = mount(ConnectivityBanner)
    expect(w.find('[data-testid="connectivity-banner"]').exists()).toBe(false)

    conn.handleOffline(new Date(2026, 10, 26, 11, 16))
    await flushPromises()
    expect(w.get('[data-testid="connectivity-banner"]').attributes('data-tone')).toBe('offline')

    await conn.handleOnline()
    await flushPromises()
    expect(refresh).toHaveBeenCalledTimes(1)
    expect(w.get('[data-testid="connectivity-banner"]').text()).toContain('Reconnected – refreshed.')
    off()
  })

  it('back online without a page refresh: offers "Reload page"', async () => {
    const conn = await import('~/composables/useConnectivity')
    const { default: ConnectivityBanner } = await import('~/components/layout/ConnectivityBanner.vue')
    const w = mount(ConnectivityBanner)
    conn.handleOffline()
    await conn.handleOnline()
    await flushPromises()
    expect(w.find('[data-testid="connectivity-reload"]').exists()).toBe(true)
  })

  it('the SignalR provider reports its state, the layout shows the banner, pages register refreshes', () => {
    const app = resolve(__dirname, '../../../src/frontend/web/app')
    const provider = readFileSync(resolve(app, 'services/maintenance/HeimdallSignalRMaintenanceProvider.ts'), 'utf8')
    for (const s of ["setLiveConnectionState('reconnecting')", "setLiveConnectionState('connected')", "setLiveConnectionState('disconnected')"]) expect(provider).toContain(s)
    expect(readFileSync(resolve(app, 'layouts/shadcn-dashboard.vue'), 'utf8')).toContain('<LayoutConnectivityBanner />')
    for (const page of ['pages/dashboard/tickets/index.vue', 'pages/dashboard/tasks/index.vue', 'pages/dashboard/overview.vue', 'pages/dashboard/machines/index.vue', 'pages/dashboard/inventory/index.vue']) {
      expect(readFileSync(resolve(app, page), 'utf8')).toContain('onReconnectRefresh(')
    }
    expect(readFileSync(resolve(app, 'plugins/chunk-error-offline.client.ts'), 'utf8')).toContain('markPageUnavailableOffline(to.fullPath)')
  })
})
