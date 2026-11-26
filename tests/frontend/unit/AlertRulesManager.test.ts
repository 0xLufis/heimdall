import { describe, it, expect, vi, beforeEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'

// Alert rules and alerts come from the backend; AlertRaised arrives over the hub.
const hub = vi.hoisted(() => ({ listener: null as null | ((e: any) => void) }))
vi.mock('../../../src/frontend/web/app/services/maintenance', () => ({
  getMaintenanceService: () => ({ subscribeToEvents: (l: (e: any) => void) => { hub.listener = l; return () => {} } })
}))

const RULE = { id: 'r-1', name: 'Spindle hot', description: 'bearing', isEnabled: true, conditionType: 'MetricThreshold', metric: 'temperature_c', comparison: 'GreaterThan', threshold: 72, severity: 'Critical', cooldownSeconds: 600, organizationId: 'org-a', machineId: null }
const ALERT = { id: 'a-1', ruleId: 'r-1', ruleName: 'Spindle hot', machineId: 'm-1', conditionType: 'MetricThreshold', severity: 'Critical', message: 'temperature_c 80 > 72', observedValue: 80.123, threshold: 72, triggeredAt: '2026-11-13T08:00:00Z', acknowledgedAt: null }
const calls: Array<{ url: string; opts: any }> = []

globalThis.$fetch = vi.fn(async (url: string, opts: any = {}) => {
  calls.push({ url, opts })
  if (url === '/api/v1/alert-rules' && !opts.method) return [RULE]
  if (url === '/api/v1/alerts') return [ALERT]
  if (url === '/api/machines') return [{ id: 'm-1', displayName: 'OP20 Laser' }]
  if (url === '/api/v1/alert-rules' && opts.method === 'POST') return { ...RULE, ...opts.body, id: 'r-2' }
  if (url.startsWith('/api/v1/alert-rules/') && opts.method === 'PUT') return { ...RULE, ...opts.body }
  if (url.startsWith('/api/v1/alert-rules/') && opts.method === 'DELETE') return null
  if (url.endsWith('/acknowledge')) return { ...ALERT, acknowledgedAt: '2026-11-13T09:00:00Z', acknowledgedBy: 'Tess' }
  if (url === '/api/telemetry/metrics') return { metrics: [] }
  return []
}) as any

import { useAlertRules } from '../../../src/frontend/web/app/composables/useAlertRules'
import AlertRulesManager from '../../../src/frontend/web/app/components/analytics/AlertRulesManager.vue'
import { fromBackendRule, toBackendRule, fromBackendAlert, operatorOf, previewRuleMatches, categoryOf } from '../../../src/frontend/web/app/utils/alertRules'

describe('alert rule mapping', () => {
  it('maps backend rules both ways, with the string enums the API uses', () => {
    const rule = fromBackendRule(RULE)
    expect(rule).toMatchObject({ conditionType: 'MetricThreshold', metricKey: 'temperature_c', condition: '>', threshold: 72, severity: 'Critical', cooldownMinutes: 10, targetType: 'all', category: 'thermal' })
    expect(toBackendRule(rule)).toMatchObject({ metric: 'temperature_c', comparison: 'GreaterThan', threshold: 72, severity: 'Critical', cooldownSeconds: 600, machineId: null, isEnabled: true })
    expect(operatorOf(4)).toBe('<=')
    const stale = fromBackendRule({ id: 's', name: 'quiet', conditionType: 'TelemetryStale', staleAfterSeconds: 120, severity: 2 })
    expect(stale).toMatchObject({ category: 'staleness', threshold: 120, unit: 's', severity: 'Warning' })
    expect(toBackendRule({ ...stale, staleAfterSeconds: 90 })).toMatchObject({ conditionType: 'TelemetryStale', staleAfterSeconds: 90 })
    expect(toBackendRule({ ...stale, staleAfterSeconds: 90 })).not.toHaveProperty('metric')
    expect(categoryOf('OpenTickets')).toBe('tickets')
  })

  it('maps stored alerts and hub AlertRaised payloads', () => {
    const rules = [fromBackendRule(RULE)]
    expect(fromBackendAlert(ALERT, rules, { 'm-1': 'OP20' })).toMatchObject({ id: 'a-1', targetName: 'OP20', measuredValue: 80.12, status: 'active', unit: '', condition: '>' })
    const raised = fromBackendAlert({ alertId: 'a-9', ruleId: 'r-1', ruleName: 'Spindle hot', stationId: 'm-1', severity: 'Warning', message: 'm', triggeredAt: 'now' }, rules)
    expect(raised).toMatchObject({ id: 'a-9', targetId: 'm-1', severity: 'Warning', measuredValue: null })
  })

  it('previews matching metric rules without side effects', () => {
    const rules = [fromBackendRule(RULE), fromBackendRule({ ...RULE, id: 'r-off', isEnabled: false })]
    expect(previewRuleMatches(rules, { targetId: 'x', targetName: 'x', targetType: 'machine', metrics: { temperature_c: 90 } }).map(r => r.id)).toEqual(['r-1'])
    expect(previewRuleMatches(rules, { targetId: 'x', targetName: 'x', targetType: 'machine', metrics: { temperature_c: 50 } })).toEqual([])
  })
})

describe('useAlertRules (backend-backed)', () => {
  beforeEach(() => { calls.length = 0 })

  it('loads rules and alerts from the backend, prepends AlertRaised and acknowledges through the API', async () => {
    const { rules, alerts, refresh, acknowledgeAlert } = useAlertRules()
    await refresh()
    expect(rules.value.map(r => [r.id, r.triggerCount])).toEqual([['r-1', 1]])
    expect(alerts.value[0]).toMatchObject({ id: 'a-1', targetName: 'OP20 Laser' })

    hub.listener?.({ type: 'AlertRaised', alert: { alertId: 'a-2', ruleId: 'r-1', ruleName: 'Spindle hot', stationId: 'm-1', severity: 'Critical', message: 'again', triggeredAt: '2026-11-13T08:05:00Z' }, timestamp: '' })
    expect(alerts.value.map(a => a.id)).toEqual(['a-2', 'a-1'])
    hub.listener?.({ type: 'AlertRaised', alert: { alertId: 'a-2' }, timestamp: '' })
    expect(alerts.value).toHaveLength(2)

    await acknowledgeAlert('a-1')
    expect(calls.some(c => c.url === '/api/v1/alerts/a-1/acknowledge' && c.opts.method === 'POST')).toBe(true)
    expect(alerts.value.find(a => a.id === 'a-1')).toMatchObject({ status: 'acknowledged', acknowledgedBy: 'Tess' })
  })

  it('creates, toggles and deletes rules in the backend', async () => {
    const { rules, addRule, toggleRule, deleteRule, refresh } = useAlertRules()
    await refresh()
    const created = await addRule({
      name: 'Air flow', description: '', conditionType: 'MetricThreshold', targetType: 'all', metricKey: 'airflow_lpm', metricLabel: 'Air Flow',
      condition: '<', threshold: 120, unit: 'L/min', severity: 'Warning', enabled: true, cooldownMinutes: 10
    })
    const post = calls.find(c => c.opts.method === 'POST' && c.url === '/api/v1/alert-rules')!
    expect(post.opts.body).toMatchObject({ metric: 'airflow_lpm', comparison: 'LessThan', threshold: 120, cooldownSeconds: 600 })
    expect(rules.value.some(r => r.id === created.id)).toBe(true)

    await toggleRule('r-1')
    const put = calls.find(c => c.opts.method === 'PUT')!
    expect(put.url).toBe('/api/v1/alert-rules/r-1')
    expect(put.opts.body.isEnabled).toBe(false)

    await deleteRule(created.id)
    expect(rules.value.some(r => r.id === created.id)).toBe(false)
  })
})

describe('AlertRulesManager', () => {
  it('renders the backend state, without auto-ticket claims', async () => {
    const wrapper = mount(AlertRulesManager, {
      global: {
        stubs: {
          Dialog: { template: '<div><slot /></div>' },
          DialogContent: { template: '<div><slot /></div>' },
          DialogHeader: { template: '<div><slot /></div>' },
          DialogTitle: { template: '<div><slot /></div>' },
          DialogDescription: { template: '<div><slot /></div>' },
          Card: { template: '<div><slot /></div>' },
          Badge: { template: '<span><slot /></span>' },
          Button: { template: '<button><slot /></button>' }
        }
      }
    })
    await flushPromises()
    const text = wrapper.text()
    expect(text).toContain('Active Rule Alerts')
    expect(text).toContain('Evaluated by the backend')
    expect(text).toContain('Stored in the backend for your organisation')
    expect(text).not.toContain('Auto-Ticket Log')
    expect(text).not.toContain('Auto-Dispatch Maintenance Ticket')
    expect(wrapper.find('[data-testid="rule-condition-type"]').exists()).toBe(true)
  })
})

describe('AlertRulesManager: edit, delete, one metric name (round 3 UI review)', () => {
  const stubs = {
    Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
    DialogContent: { template: '<div><slot /></div>' },
    DialogHeader: { template: '<div><slot /></div>' },
    DialogTitle: { template: '<div data-dialog-title><slot /></div>' },
    DialogDescription: { template: '<div><slot /></div>' },
    DialogFooter: { template: '<div><slot /></div>' },
    Card: { template: '<div><slot /></div>' },
    Badge: { template: '<span><slot /></span>' },
    Button: { template: '<button><slot /></button>' },
    NuxtLink: { template: '<a><slot /></a>' }
  }
  const openRulesTab = async () => {
    const wrapper = mount(AlertRulesManager, { global: { stubs } })
    await flushPromises()
    await wrapper.findAll('button').find(b => b.text().startsWith('Rule Catalog'))!.trigger('click')
    return wrapper
  }

  beforeEach(async () => {
    calls.length = 0
    await useAlertRules().refresh()
  })

  it('names a threshold rule\'s metric by the catalogue name everywhere, the key only when the catalogue lacks it', async () => {
    const { rules, addRule } = useAlertRules()
    await addRule({
      name: 'Motor hot', description: '', conditionType: 'MetricThreshold', targetType: 'all', metricKey: 'motor_temp_c', metricLabel: 'Core Bearing Temp',
      condition: '>', threshold: 90, unit: '°C', severity: 'Warning', enabled: true, cooldownMinutes: 5
    })
    expect(rules.value.find(r => r.name === 'Motor hot')!.metricLabel).toBe('Spindle / Motor Temperature Drift')
    expect(rules.value.find(r => r.id === 'r-1')!.metricLabel).toBe('temperature_c')
  })

  it('edits a rule in the same dialog, prefilled, and saves it with PUT and a toast', async () => {
    const wrapper = await openRulesTab()
    await wrapper.get('[data-action="edit-rule"]').trigger('click')
    expect(wrapper.text()).toContain('Edit alert rule')
    const name = wrapper.get('input[placeholder^="e.g., High-Voltage"]')
    expect((name.element as HTMLInputElement).value).toBe('Spindle hot')
    await name.setValue('Spindle very hot')
    await wrapper.get('[data-testid="alert-rule-save"]').trigger('click')
    await flushPromises()
    const put = calls.find(c => c.opts.method === 'PUT')!
    expect(put.url).toBe('/api/v1/alert-rules/r-1')
    expect(put.opts.body).toMatchObject({ name: 'Spindle very hot', metric: 'temperature_c', threshold: 72 })
    expect(calls.some(c => c.opts.method === 'POST')).toBe(false)
  })

  it('deletes only after a confirmation that names the rule; the trash icon has an accessible name', async () => {
    const wrapper = await openRulesTab()
    const trash = wrapper.get('[data-action="delete-rule"]')
    expect(trash.attributes('aria-label')).toMatch(/^Delete rule /)
    await trash.trigger('click')
    expect(calls.some(c => c.opts.method === 'DELETE')).toBe(false)
    expect(wrapper.text()).toMatch(/Delete rule ".+"\?/)
    await wrapper.get('[data-testid="confirm-action"]').trigger('click')
    await flushPromises()
    expect(calls.some(c => c.opts.method === 'DELETE')).toBe(true)
  })

  it('an empty catalogue says what a rule is and offers "New rule"; the station is a picker, not a GUID field', async () => {
    const { rules, deleteRule } = useAlertRules()
    for (const r of [...rules.value]) await deleteRule(r.id)
    const wrapper = await openRulesTab()
    const empty = wrapper.get('[data-testid="alert-rules-empty"]')
    expect(empty.text()).toContain('No alert rules yet')
    await empty.get('button').trigger('click')
    expect(wrapper.text()).toContain('New alert rule')
    expect(wrapper.html()).not.toContain('Station GUID')
    expect(wrapper.find('#alert-rule-station').exists()).toBe(true)
  })
})
