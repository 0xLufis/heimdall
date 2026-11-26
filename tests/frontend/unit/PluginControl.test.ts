import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import {
  commandOfControl, configurationFromForm, parseConfigurationJson, pluginControlsFor, schemaFields, validatePluginControlBody
} from '~/utils/pluginControl'
import type { AgentCommandRow } from '~/utils/pluginPush'
import type { ReportedPlugin } from '~/utils/agentPlugins'

/**
 * Plugin controls on the client PC page (Software, Plugins): start / stop / restart for service plugins, rollback
 * where the agent keeps a previous version, configure (schema form or JSON editor), each queued as a signed
 * PLUGIN_CONTROL command through POST /api/clients/{id}/plugin-control and followed in the command list.
 */
vi.mock('~/components/ui/dialog', () => {
  const pass = (name: string, tag = 'div') => defineComponent({ name, inheritAttrs: false, setup: (_p, { slots, attrs }) => () => h(tag, attrs, slots.default?.()) })
  return {
    Dialog: defineComponent({ name: 'Dialog', props: ['open'], emits: ['update:open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
    DialogContent: pass('DialogContent'), DialogScrollContent: pass('DialogScrollContent'), DialogHeader: pass('DialogHeader'), DialogFooter: pass('DialogFooter'),
    DialogTitle: pass('DialogTitle', 'h2'), DialogDescription: pass('DialogDescription', 'p')
  }
})

import PluginControlDialog from '~/components/plugins/PluginControlDialog.vue'

const PC = '7b0c5c1e-4a53-4f0e-9a55-0d0f4d0c2a11'
const reported = (over: Partial<ReportedPlugin> = {}): ReportedPlugin => ({
  pluginId: 'acme.gauge', name: 'Gauge reader', version: '1.3.0', previousVersion: '1.2.0', kind: 'Service', isBuiltIn: false, isSigned: true, enabled: true,
  state: 'Running', health: 'Healthy', restarts: 0, capabilities: [], confinement: null, ...over
})

describe('plugin control request', () => {
  it('keeps only the fields of the chosen operation and canonicalises id and operation', () => {
    expect(validatePluginControlBody({ pluginId: ' Acme.Gauge ', operation: 'STOP', configuration: { a: 1 }, actionName: 'x' }))
      .toEqual({ body: { pluginId: 'acme.gauge', operation: 'stop' } })
    expect(validatePluginControlBody({ pluginId: 'acme.gauge', operation: 'configure', enabled: false, configuration: { sampleRateHz: 2000 }, actionName: 'x' }))
      .toEqual({ body: { pluginId: 'acme.gauge', operation: 'configure', enabled: false, configuration: { sampleRateHz: 2000 } } })
    expect(validatePluginControlBody({ pluginId: 'heimdall.kiosk-browser', operation: 'action', actionName: ' reload ', arguments: { hard: true } }))
      .toEqual({ body: { pluginId: 'heimdall.kiosk-browser', operation: 'action', actionName: 'reload', arguments: { hard: true } } })
  })

  it('refuses what the backend would refuse', () => {
    for (const bad of [
      null, [], 'start',
      { pluginId: '../etc', operation: 'start' },
      { pluginId: 'con.plugin', operation: 'start' },
      { pluginId: 'acme.gauge', operation: 'uninstall' },
      { pluginId: 'acme.gauge', operation: 'configure' },
      { pluginId: 'acme.gauge', operation: 'configure', configuration: {} },
      { pluginId: 'acme.gauge', operation: 'configure', configuration: [1] },
      { pluginId: 'acme.gauge', operation: 'configure', enabled: 'yes' },
      { pluginId: 'acme.gauge', operation: 'action' },
      { pluginId: 'acme.gauge', operation: 'action', actionName: 'x'.repeat(101) },
      { pluginId: 'acme.gauge', operation: 'action', actionName: 'reload', arguments: 'all' }
    ]) {
      expect(validatePluginControlBody(bad), JSON.stringify(bad)).toHaveProperty('error')
    }
  })

  it('offers start / stop / restart for service plugins only, and rollback only with a kept version', () => {
    expect(pluginControlsFor({ kind: 'Service', previousVersion: '1.2.0' })).toEqual({ lifecycle: true, rollback: true, configure: true })
    expect(pluginControlsFor({ kind: 'Command', previousVersion: null })).toEqual({ lifecycle: false, rollback: false, configure: true })
    expect(pluginControlsFor({ kind: 'service', previousVersion: ' ' }).rollback).toBe(false)
  })

  it('finds the command a request queued by its summary and time', () => {
    const sent = Date.parse('2026-11-22T10:00:00Z')
    const rows: AgentCommandRow[] = [
      { id: 'old', type: 'PLUGIN_CONTROL', status: 'completed', createdAt: '2026-11-22T09:00:00Z', summary: 'Plugin acme.gauge: stop' },
      { id: 'other-op', type: 'PLUGIN_CONTROL', status: 'queued', createdAt: '2026-11-22T10:00:01Z', summary: 'Plugin acme.gauge: start' },
      { id: 'mine', type: 'PLUGIN_CONTROL', status: 'delivered', createdAt: '2026-11-22T10:00:02Z', summary: 'Plugin acme.gauge: stop' },
      { id: 'later', type: 'PLUGIN_CONTROL', status: 'queued', createdAt: '2026-11-22T10:00:05Z', summary: 'Plugin acme.gauge: stop' }
    ]
    expect(commandOfControl(rows, sent, 'acme.gauge', 'stop')?.id).toBe('mine')
    expect(commandOfControl(rows, sent, 'acme.gauge', 'restart')).toBeNull()
  })
})

describe('plugin configure form', () => {
  const schema = {
    properties: {
      sampleRateHz: { type: 'integer', minimum: 100, maximum: 10000, default: 2000 },
      apiToken: { type: 'string' },
      password: { type: 'string', secret: true, default: 'hunter2' },
      mode: { type: 'string', enum: ['Headless', 'Kiosk'] },
      verbose: { type: 'boolean' },
      hosts: { type: 'array' }
    },
    required: ['mode']
  }

  it('builds fields from the schema, secrets by flag or by name, never with a default shown', () => {
    const fields = schemaFields(schema)!
    expect(fields.map(f => f.name)).toEqual(['apiToken', 'hosts', 'mode', 'password', 'sampleRateHz', 'verbose'])
    expect(fields.find(f => f.name === 'apiToken')!.secret).toBe(true)
    expect(fields.find(f => f.name === 'password')).toMatchObject({ secret: true, defaultText: '' })
    expect(fields.find(f => f.name === 'sampleRateHz')).toMatchObject({ defaultText: '2000', minimum: 100, maximum: 10000 })
    expect(fields.find(f => f.name === 'mode')).toMatchObject({ required: true, options: ['Headless', 'Kiosk'] })
    expect(schemaFields(null)).toBeNull()
    expect(schemaFields({ properties: {} })).toBeNull()
  })

  it('sends only the values entered, typed, removals as null, and reports out-of-range values', () => {
    const fields = schemaFields(schema)!
    expect(configurationFromForm(fields, { sampleRateHz: '4000', verbose: 'false', hosts: 'a, b ,', apiToken: '' }, new Set(['mode'])))
      .toEqual({ configuration: { sampleRateHz: 4000, verbose: false, hosts: ['a', 'b'], mode: null }, problems: [] })
    expect(configurationFromForm(fields, { sampleRateHz: '50', mode: 'Desktop' }).problems).toHaveLength(2)
    expect(configurationFromForm(fields, { sampleRateHz: '2.5' }).problems[0]).toMatch(/whole number/)
  })

  it('reads the JSON editor as an object only', () => {
    expect(parseConfigurationJson('')).toEqual({ configuration: {} })
    expect(parseConfigurationJson('{ "a": 1, "b": null }')).toEqual({ configuration: { a: 1, b: null } })
    expect(parseConfigurationJson('[1]')).toHaveProperty('error')
    expect(parseConfigurationJson('{ a: 1 }')).toHaveProperty('error')
  })
})

describe('PluginControlDialog', () => {
  let fetchMock: ReturnType<typeof vi.fn>
  let commands: AgentCommandRow[]
  beforeEach(() => {
    commands = []
    fetchMock = vi.fn(async (url: string, _options?: any) => {
      if (url.endsWith('/plugin-control')) {
        commands.push({ id: 'cmd-1', type: 'PLUGIN_CONTROL', status: 'queued', createdAt: new Date().toISOString(), summary: `Plugin acme.gauge: ${_options.body.operation}` })
        return { message: 'Command queued successfully' }
      }
      if (url.includes('/api/v1/AgentCommand/')) return { items: commands }
      throw new Error(`unexpected ${url}`)
    })
    vi.stubGlobal('$fetch', fetchMock)
  })
  afterEach(() => { vi.unstubAllGlobals() })

  const open = async (props: Record<string, unknown>) => {
    const wrapper = mount(PluginControlDialog, {
      props: { open: false, clientPcId: PC, clientPcName: 'PRESS-IPC-01', organizationId: 'org-a', plugin: reported(), operation: 'rollback', ...props },
      global: { stubs: { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } }
    })
    await wrapper.setProps({ open: true })
    await flushPromises()
    return wrapper
  }

  it('asks before a rollback, then shows queued and the agent\'s outcome', async () => {
    const wrapper = await open({ operation: 'rollback' })
    expect(wrapper.get('[data-testid="plugin-control-question"]').text()).toMatch(/from 1\.3\.0 to 1\.2\.0/)
    expect(fetchMock).not.toHaveBeenCalled()
    await wrapper.get('[data-testid="plugin-control-send"]').trigger('click')
    await flushPromises()
    const [url, options] = fetchMock.mock.calls[0]!
    expect(url).toBe(`/api/clients/${PC}/plugin-control`)
    expect(options.body).toEqual({ pluginId: 'acme.gauge', operation: 'rollback' })
    expect(wrapper.get('[data-testid="plugin-control-result"]').attributes('data-delivery')).toBe('queued')

    commands[0] = { ...commands[0]!, status: 'failed', result: 'No previous version to roll back to' }
    await wrapper.get('[data-testid="plugin-control-refresh"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-control-result"]').attributes('data-delivery')).toBe('failed')
    expect(wrapper.get('[data-testid="plugin-control-detail"]').text()).toContain('No previous version to roll back to')
  })

  it('configure with a schema: sends only the typed values, secrets as typed, and never shows them back', async () => {
    const wrapper = await open({ operation: 'configure', schema: { properties: { sampleRateHz: { type: 'integer' }, apiToken: { type: 'string', secret: true } } } })
    const secret = wrapper.get('input[data-testid="plugin-control-field-apiToken"]')
    expect(secret.attributes('type')).toBe('password')
    await wrapper.get('input[data-testid="plugin-control-field-sampleRateHz"]').setValue('1500')
    await secret.setValue('s3cr3t-value')
    await wrapper.get('[data-testid="plugin-control-send"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls[0]![1].body).toEqual({ pluginId: 'acme.gauge', operation: 'configure', configuration: { sampleRateHz: 1500, apiToken: 's3cr3t-value' } })
    expect(wrapper.html()).not.toContain('s3cr3t-value')
  })

  it('configure without a schema: a validated JSON editor, nothing sent while it is invalid or empty', async () => {
    const wrapper = await open({ operation: 'configure', schema: null })
    expect(wrapper.find('[data-testid="plugin-control-json"]').exists()).toBe(true)
    await wrapper.get('[data-testid="plugin-control-send"]').trigger('click')
    expect(wrapper.get('[data-testid="plugin-control-problems"]').text()).toMatch(/Nothing to change/)
    await wrapper.get('textarea').setValue('{ broken')
    await wrapper.get('[data-testid="plugin-control-send"]').trigger('click')
    expect(wrapper.get('[data-testid="plugin-control-problems"]').text()).toMatch(/Not valid JSON/)
    expect(fetchMock).not.toHaveBeenCalled()
    await wrapper.get('textarea').setValue('{ "stationId": "OP10-LOAD" }')
    await wrapper.get('[data-testid="plugin-control-send"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls[0]![1].body).toEqual({ pluginId: 'acme.gauge', operation: 'configure', configuration: { stationId: 'OP10-LOAD' } })
  })

  it('says why when the server refuses a PC without an organisation', async () => {
    fetchMock.mockImplementationOnce(async () => { throw Object.assign(new Error('Forbidden'), { statusCode: 403, data: { message: 'Only system administrators may control a client PC without an organisation.' } }) })
    const wrapper = await open({ operation: 'stop', organizationId: null })
    await wrapper.get('[data-testid="plugin-control-send"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="plugin-control-result"]').attributes('data-delivery')).toBe('not-queued')
    expect(wrapper.get('[data-testid="plugin-control-detail"]').text()).toMatch(/Assign it to an organisation first/)
  })
})

describe('client PC page wiring', () => {
  const page = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/clients/[id].vue'), 'utf8')
  it('shows the controls column only with EndpointConfigManagement and blocks PCs without an organisation for non-system administrators', () => {
    expect(page).toMatch(/pluginColumnsShown = computed[^\n]*canManageEndpoints\.value/)
    expect(page).toContain('mayControlClientPc(controller.value.organizationId, canAdministerSystem.value)')
    expect(page).toContain('<PluginControlDialog')
  })
})
