import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'
import { certificateChain, certificateState, validityRemaining, type IssuedCertificateRecord, type TrustedCa } from '~/utils/pki'
import { buildBreadcrumbTrail } from '~/composables/usePageBreadcrumb'
import { isRegisteredSkeletonRoute } from '~/utils/pageSkeleton'

/**
 * The ticket template (error definition) page with its version history, the alert rule page with
 * the alerts it raised, and the issued certificate page (subject, validity, chain, revocation,
 * binding): render with data, not found, their lists link to them, and the writes they make.
 */
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn() }) }))
vi.mock('~/services/maintenance', () => ({ getMaintenanceService: () => ({ subscribeToEvents: () => () => {} }) }))
const session = { role: 'system_admin' }
vi.mock('~/composables/useAuthSession', async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>()
  const { ref: vueRef, computed: vueComputed } = await import('vue')
  return {
    ...actual,
    useAuthSession: () => {
      // Read per call: the role is a plain test variable, not reactive state.
      const isIt = vueComputed(() => ['system_admin', 'it_admin'].includes(session.role))
      return {
        userRole: vueRef(session.role), user: vueRef({ id: 'u', name: 'Admin' }), isAuthenticated: vueRef(true), isItAdmin: isIt, canManageActiveDirectory: isIt,
        canManageEndpoints: vueRef(true), canManageFunctionalSettings: vueRef(true)
      }
    }
  }
})
vi.mock('~/components/common/ConfirmActionDialog.vue', () => ({
  default: defineComponent({
    name: 'ConfirmActionDialog', props: ['open', 'title'], emits: ['update:open', 'confirm'],
    setup: (p, { emit, slots }) => () => p.open ? h('div', { 'data-confirm': p.title }, [slots.default?.(), h('button', { 'data-confirm-yes': '', onClick: () => emit('confirm') }, 'yes')]) : null
  })
}))

const hrefOf = (to: any) => typeof to === 'string' ? to : `${to.path}${to.query ? `?${new URLSearchParams(to.query).toString()}` : ''}`
const NuxtLink = defineComponent({ name: 'NuxtLink', props: ['to'], setup: (p, { slots }) => () => h('a', { href: hrefOf(p.to) }, slots.default?.()) })
const stubs = { NuxtLink, Icon: true, ClientOnly: { template: '<div><slot /></div>' } }

const TEMPLATE = '11111111-2222-4333-8444-555555555555'
const templates = [
  {
    id: TEMPLATE, category: 'Error', errorGroup: 'Fastening', errorCode: 'E_TORQUE_LOW', numericCode: 4012, currentVersion: 3, contentHash: 'abcdef0123456789abcdef',
    shortDescription: 'Torque below tolerance', detailedDescription: 'The final torque stayed under the lower limit.', targetKanbanState: 'Open', defaultTags: ['torque', 'fastening'],
    sampleFbState: { blockName: 'FB_Screwdriver', state: 'ERROR', errorCode: '16#4012' }, affectedMachineTypes: ['FasteningStation'], assignedTechnologies: ['Fastening'], assignedMachineGroups: []
  },
  { id: 'builtin-2', category: 'Prevention', errorGroup: 'General', errorCode: 'P_CHECK', shortDescription: 'Periodic check', detailedDescription: '', targetKanbanState: 'Open', defaultTags: [] }
]
const versions = [
  { definitionId: TEMPLATE, version: 3, catalogRevision: 12, errorCode: 'E_TORQUE_LOW', numericCode: 4012, category: 'Error', errorGroup: 'Fastening', shortDescription: 'Torque below tolerance', changeKind: 'Content', isRetired: false, contentHash: 'c', validFrom: '2026-11-10T08:00:00Z', createdBy: 'Eva' },
  { definitionId: TEMPLATE, version: 2, catalogRevision: 9, errorCode: 'E_TORQUE_LOW', numericCode: 4012, category: 'Error', errorGroup: 'Fastening', shortDescription: 'Torque too low', changeKind: 'Renumbered, Renamed', isRetired: false, contentHash: 'b', validFrom: '2026-10-01T08:00:00Z', createdBy: 'Eva' },
  { definitionId: TEMPLATE, version: 1, catalogRevision: 4, errorCode: 'E_TORQUE', numericCode: null, category: 'Error', errorGroup: 'Fastening', shortDescription: 'Torque too low', changeKind: 'Created', isRetired: false, contentHash: 'a', validFrom: '2026-09-01T08:00:00Z', createdBy: 'system' }
]

const RULE = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'
const STATION = '008ed0dd-9223-54b8-a191-8d76b5af4f3f'
const backendRules = [
  { id: RULE, name: 'Spindle vibration high', description: 'Bearing wear indicator', conditionType: 'MetricThreshold', metric: 'vibration_mms', comparison: 'GreaterThan', threshold: 4.5, severity: 'Critical', isEnabled: true, cooldownSeconds: 900, machineId: STATION, organizationId: 'org-1' },
  { id: 'rule-2', name: 'Silent station', description: '', conditionType: 'TelemetryStale', staleAfterSeconds: 300, severity: 'Warning', isEnabled: false, cooldownSeconds: 1800, organizationId: null }
]
const backendAlerts = [
  { id: 'al-1', ruleId: RULE, ruleName: 'Spindle vibration high', conditionType: 'MetricThreshold', machineId: STATION, severity: 'Critical', message: 'vibration 5.2', observedValue: 5.2, threshold: 4.5, triggeredAt: '2026-11-16T07:00:00Z' },
  { id: 'al-2', ruleId: RULE, ruleName: 'Spindle vibration high', conditionType: 'MetricThreshold', machineId: STATION, severity: 'Critical', message: 'vibration 4.9', observedValue: 4.9, threshold: 4.5, triggeredAt: '2026-11-15T07:00:00Z', acknowledgedAt: '2026-11-15T08:00:00Z', acknowledgedBy: 'Hal' },
  { id: 'al-3', ruleId: 'rule-2', ruleName: 'Silent station', conditionType: 'TelemetryStale', machineId: STATION, severity: 'Warning', message: 'silent', triggeredAt: '2026-11-14T07:00:00Z' }
]

const CERT = 'cert-0001'
const cert = (overrides: Partial<IssuedCertificateRecord> = {}): IssuedCertificateRecord => ({
  id: CERT, clientPcId: 'pc-1', commonName: 'IPC-L01-MAIN', thumbprint: 'AB12CD34EF', issuer: 'CN=Heimdall Issuing CA, O=Plant', serialNumber: '0A1B', status: 'Active',
  validFrom: '2026-01-01T00:00:00Z', validTo: '2099-01-01T00:00:00Z', profileName: 'Kiosk workstation', adOuPath: 'OU=Line01,DC=factory', isRootCa: false,
  rawPem: '-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----', createdAt: '2026-01-01T00:00:00Z', revokedAt: null, revocationReason: null, revokedBy: null, organizationId: 'org-1', ...overrides
})
const caRecord = cert({ id: 'ca-1', clientPcId: null, commonName: 'Heimdall Issuing CA', thumbprint: 'CA00', issuer: 'CN=Plant Root CA', isRootCa: true, profileName: null, adOuPath: null, organizationId: null })
const trust = (overrides: Partial<TrustedCa>): TrustedCa => ({
  id: 't-1', subject: 'CN=Plant Root CA, O=Plant', issuer: 'CN=Plant Root CA, O=Plant', thumbprint: 'ROOT00', serialNumber: '01', source: 'imported', status: 'Active', isSelfSigned: true,
  validFrom: '2020-01-01T00:00:00Z', validTo: '2040-01-01T00:00:00Z', rawPem: null, csrPem: null, createdBy: null, notes: null, createdAt: null, ...overrides
})

let fetchMock: ReturnType<typeof vi.fn>
let certificates: IssuedCertificateRecord[]

const mountPage = async (load: () => Promise<any>, start: string) => {
  const router = createRouter({ history: createMemoryHistory(), routes: [
    { path: '/dashboard/tickets/templates/:id', component: { render: () => null } },
    { path: '/dashboard/analytics/alert-rules/:id', component: { render: () => null } },
    { path: '/dashboard/admin/pki/certificates/:id', component: { render: () => null } },
    { path: '/:pathMatch(.*)*', component: { render: () => null } }
  ] })
  await router.push(start)
  await router.isReady()
  const wrapper = mount((await load()).default, { global: { plugins: [router], stubs }, attachTo: document.body })
  await flushPromises()
  await flushPromises()
  return { wrapper, hrefs: () => wrapper.findAll('a').map(a => a.attributes('href')) }
}

beforeEach(() => {
  session.role = 'system_admin'
  certificates = [cert(), cert({ id: 'cert-0002', commonName: 'anna@plant.org', thumbprint: 'FF00', clientPcId: null, status: 'Revoked', revokedAt: '2026-11-01T10:00:00Z', revocationReason: 'KeyCompromise', revokedBy: 'it.admin' })]
  const states = new Map<string, any>()
  vi.stubGlobal('definePageMeta', vi.fn())
  vi.stubGlobal('useHead', vi.fn())
  vi.stubGlobal('useState', (key: string, init?: () => any) => {
    if (!states.has(key)) states.set(key, ref(init ? init() : undefined))
    return states.get(key)
  })
  fetchMock = vi.fn((url: string, options?: any) => {
    const method = options?.method ?? 'GET'
    if (url === '/api/v1/ticket-templates') return Promise.resolve({ templates })
    if (url === `/api/v1/ticket-templates/${TEMPLATE}/versions`) return Promise.resolve(versions)
    if (/\/api\/tickets\/templates\/.+\/versions$/.test(url)) return Promise.reject({ statusCode: 404 })
    if (url === '/api/v1/alert-rules') return Promise.resolve(backendRules)
    // `ruleId` filters in the backend, before the limit; without it the latest alerts of all rules.
    if (url === '/api/v1/alerts') return Promise.resolve(options?.query?.ruleId ? backendAlerts.filter(a => a.ruleId === options.query.ruleId) : backendAlerts)
    if (/\/alerts\/al-1\/acknowledge$/.test(url)) return Promise.resolve({ ...backendAlerts[0], acknowledgedAt: '2026-11-16T09:00:00Z', acknowledgedBy: 'Admin' })
    if (url === `/api/v1/alert-rules/${RULE}` && method === 'PUT') return Promise.resolve({ ...backendRules[0], isEnabled: options.body.isEnabled })
    if (url === '/api/machines') return Promise.resolve([{ id: STATION, displayName: 'L01-OP100 – Cover Fastener' }])
    if (url === '/api/v1/certificatemanagement') return Promise.resolve(certificates)
    if (url === '/api/v1/certificatemanagement/root-ca') return Promise.resolve(caRecord)
    if (url === '/api/v1/certificatemanagement/trust-store') return Promise.resolve([trust({})])
    if (/\/api\/pki\/certificates\/.+\/revoke$/.test(url)) { certificates = certificates.map(c => c.id === CERT ? { ...c, status: 'Revoked', revokedAt: '2026-11-16T09:00:00Z', revocationReason: options.body.reason, revokedBy: 'Admin' } : c); return Promise.resolve({}) }
    return Promise.resolve([])
  })
  vi.stubGlobal('$fetch', fetchMock)
})

describe('ticket template page /dashboard/tickets/templates/<id>', () => {
  const page = (ref: string) => mountPage(() => import('~/pages/dashboard/tickets/templates/[id].vue'), `/dashboard/tickets/templates/${ref}`)

  it('renders the definition, where it applies, the PLC state and the version history', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await page(TEMPLATE)
    expect(wrapper.get('[data-testid="ticket-template-title"]').text()).toBe('Torque below tolerance')
    expect(wrapper.get('[data-testid="ticket-template-category"]').text()).toBe('Error')
    const definition = wrapper.get('[data-testid="ticket-template-definition"]').text()
    for (const fact of ['The final torque stayed under the lower limit.', 'E_TORQUE_LOW', '4012', 'Fastening', 'torque, fastening']) expect(definition).toContain(fact)
    expect(wrapper.text()).toMatch(/Machine types\s*FasteningStation/)
    expect(wrapper.text()).toMatch(/Function block\s*FB_Screwdriver/)

    const rows = wrapper.get('[data-testid="ticket-template-versions"]').findAll('tr[data-row-key]')
    expect(rows.map(r => r.attributes('data-row-key'))).toEqual(['3', '2', '1'])
    expect(rows[1]!.text()).toMatch(/v2.*Renumbered.*Renamed.*Torque too low.*Eva/s)
    expect(rows[2]!.text()).toMatch(/Created\s*E_TORQUE\s*Torque too low/s)
    const facts = wrapper.get('[data-testid="ticket-template-facts"]').text()
    expect(facts).toMatch(/Current version\s*v3/)
    expect(facts).toMatch(/Catalogue revision\s*12/)
    expect(hrefs()).toEqual(expect.arrayContaining([
      '/dashboard/tickets/templates', `/dashboard/tickets?create=true&templateId=${TEMPLATE}`, `/dashboard/tickets/templates?edit=${TEMPLATE}`, '/dashboard/tickets?search=E_TORQUE_LOW'
    ]))
    wrapper.unmount()
  })

  it('resolves the error code as well as the id; a definition without recorded versions says so', async () => {
    const { wrapper } = await page('p_check')
    expect(wrapper.get('[data-testid="ticket-template-title"]').text()).toBe('Periodic check')
    expect(wrapper.get('[data-testid="ticket-template-versions"]').text()).toContain('No version is recorded.')
    expect(wrapper.text()).toContain('Every station: no machine type, technology or group is named.')
    wrapper.unmount()
  })

  it('says "not found" for an unknown reference and "no access" on 403', async () => {
    const missing = await page('nope')
    expect(missing.wrapper.get('[data-page-state]').attributes('data-page-state')).toBe('not-found')
    missing.wrapper.unmount()
    fetchMock.mockImplementation(() => Promise.reject({ statusCode: 403 }))
    const forbidden = await page(TEMPLATE)
    expect(forbidden.wrapper.get('[data-page-state]').attributes('data-page-state')).toBe('forbidden')
    forbidden.wrapper.unmount()
  })
})

describe('alert rule page /dashboard/analytics/alert-rules/<id>', () => {
  const page = (ref: string) => mountPage(() => import('~/pages/dashboard/analytics/alert-rules/[id].vue'), `/dashboard/analytics/alert-rules/${ref}`)

  it('lists the rule\'s own alerts even when none of them is among the latest of all rules, and says when there may be older ones', { timeout: 30000 }, async () => {
    // 200 alerts of this rule, all older than everything in the shared "latest of all rules" list.
    const own = Array.from({ length: 200 }, (_, i) => ({ ...backendAlerts[1]!, id: `old-${i}`, triggeredAt: new Date(Date.parse('2026-10-01T00:00:00Z') - i * 3_600_000).toISOString() }))
    const others = backendAlerts.filter(a => a.ruleId !== RULE)
    const base = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation((url: string, options?: any) => url === '/api/v1/alerts'
      ? Promise.resolve(options?.query?.ruleId === RULE ? own : others)
      : base(url, options))
    const { useAlertRules } = await import('~/composables/useAlertRules')
    await useAlertRules().refresh()
    const { wrapper } = await page(RULE)
    const section = wrapper.get('[data-testid="alert-rule-alerts"]')
    expect(section.findAll('tr[data-row-key]')).toHaveLength(200)
    expect(section.text()).toContain('The latest 200 alerts this rule raised; older ones, if it has any, are not listed here.')
    expect(wrapper.get('[data-testid="alert-rule-total"]').text()).toBe('200 listed (the latest; older ones are not counted)')
    wrapper.unmount()
  })

  it('renders the definition and the alerts the rule raised, linked to the station', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await page(RULE)
    expect(wrapper.get('[data-testid="alert-rule-title"]').text()).toBe('Spindle vibration high')
    expect(wrapper.get('[data-testid="alert-rule-state"]').text()).toBe('Enabled')
    const definition = wrapper.get('[data-testid="alert-rule-definition"]').text()
    expect(definition).toMatch(/Fires when\s*vibration_mms > 4\.5/)
    expect(definition).toMatch(/Watches\s*L01-OP100 – Cover Fastener/)
    expect(definition).toMatch(/Cooldown\s*15 min/)

    const section = wrapper.get('[data-testid="alert-rule-alerts"]')
    const rows = section.findAll('tr[data-row-key]')
    expect(rows.map(r => r.attributes('data-row-key'))).toEqual(['al-1', 'al-2'])
    expect(rows[0]!.text()).toMatch(/5\.2.*Active/s)
    expect(rows[1]!.text()).toMatch(/Acknowledged.*by Hal/s)
    // The page asks for its own rule's alerts, and words the list as what it now is.
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/alerts', { query: { ruleId: RULE, limit: 200 } })
    expect(section.text()).toContain('Every alert this rule raised, newest first.')
    expect(section.text()).not.toMatch(/among the latest|of all rules/)
    expect(wrapper.get('[data-testid="alert-rule-active"]').text()).toBe('1 active alert')
    expect(wrapper.get('[data-testid="alert-rule-total"]').text()).toBe('2 raised in all')
    expect(wrapper.get('[data-testid="alert-rule-facts"]').text()).toMatch(/Last raised\s*2026-11-16/)
    expect(hrefs()).toEqual(expect.arrayContaining([`/dashboard/machines/${STATION}`, '/dashboard/analytics?tab=rules-alerts']))

    await rows[0]!.get('[data-action="acknowledge"]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/alerts/al-1/acknowledge', { method: 'POST' })
    expect(wrapper.get('[data-testid="alert-rule-active"]').text()).toBe('0 active alerts')
    wrapper.unmount()
  })

  it('a rule without alerts says so; an unknown rule is "not found"', async () => {
    fetchMock.mockImplementation((url: string) => Promise.resolve(url === '/api/v1/alert-rules' ? backendRules : []))
    const { useAlertRules } = await import('~/composables/useAlertRules')
    await useAlertRules().refresh()
    const quiet = await page('rule-2')
    expect(quiet.wrapper.get('[data-testid="alert-rule-definition"]').text()).toMatch(/Fires when\s*No telemetry for 300 seconds/)
    expect(quiet.wrapper.get('[data-testid="alert-rule-alerts"]').text()).toMatch(/This rule has not raised an alert\..*The rule is disabled/s)
    expect(quiet.wrapper.get('[data-testid="alert-rule-facts"]').text()).toMatch(/Last raised\s*Never/)
    quiet.wrapper.unmount()
    const missing = await page('nope')
    expect(missing.wrapper.get('[data-page-state]').attributes('data-page-state')).toBe('not-found')
    missing.wrapper.unmount()
  })
})

describe('certificate helpers', () => {
  it('names the state: revoked before expired before expiring', () => {
    const now = new Date('2026-11-16T00:00:00Z')
    expect(certificateState(cert(), now)).toEqual({ label: 'Active', tone: 'ok' })
    expect(certificateState(cert({ validTo: '2026-11-30T00:00:00Z' }), now).label).toBe('Expires soon')
    expect(certificateState(cert({ validTo: '2026-01-01T00:00:00Z' }), now).label).toBe('Expired')
    expect(certificateState(cert({ status: 'Revoked', validTo: '2026-01-01T00:00:00Z' }), now)).toEqual({ label: 'Revoked', tone: 'bad' })
    expect(validityRemaining('2026-11-26T00:00:00Z', now)).toBe('in 10 days')
    expect(validityRemaining('2026-11-15T00:00:00Z', now)).toBe('1 day ago')
    expect(validityRemaining(null)).toBe('')
  })

  it('builds the chain from the Heimdall CA and the trust store, and says what it does not know', () => {
    const chain = certificateChain(cert(), caRecord, [trust({})])
    expect(chain.map(l => [l.role, l.subject, l.trust])).toEqual([
      ['certificate', 'IPC-L01-MAIN', 'trusted'], ['issuing-ca', 'Heimdall Issuing CA', 'trusted'], ['anchor', 'Plant Root CA', 'trusted']
    ])
    expect(chain[2]!.note).toMatch(/self-signed root/)
    // A disabled anchor is not trusted; an issuer nobody holds is unknown.
    expect(certificateChain(cert(), caRecord, [trust({ status: 'Disabled' })])[2]!.trust).toBe('untrusted')
    const orphan = certificateChain(cert({ issuer: 'CN=Some Other CA' }), caRecord, [trust({})])
    expect(orphan.map(l => l.trust)).toEqual(['trusted', 'unknown'])
    expect(orphan[1]!.note).toBe('not in the trust store')
    // A self-signed Heimdall CA ends the chain.
    const selfSigned = cert({ id: 'ca', commonName: 'Heimdall Root', issuer: 'CN=Heimdall Root', isRootCa: true })
    expect(certificateChain(cert({ issuer: 'CN=Heimdall Root' }), selfSigned, []).map(l => l.subject)).toEqual(['IPC-L01-MAIN', 'Heimdall Root'])
    expect(certificateChain(cert({ status: 'Revoked' }), caRecord, [])[0]!.trust).toBe('untrusted')
  })
})

describe('certificate page /dashboard/admin/pki/certificates/<id>', () => {
  const page = (ref: string) => mountPage(() => import('~/pages/dashboard/admin/pki/certificates/[id].vue'), `/dashboard/admin/pki/certificates/${ref}`)

  it('renders subject, validity, chain, revocation and what it is bound to', { timeout: 30000 }, async () => {
    const { wrapper, hrefs } = await page(CERT)
    expect(wrapper.get('[data-testid="certificate-title"]').text()).toBe('IPC-L01-MAIN')
    expect(wrapper.get('[data-testid="certificate-state"]').text()).toBe('Active')
    const subject = wrapper.get('[data-testid="certificate-subject"]').text()
    for (const fact of ['IPC-L01-MAIN', 'CN=Heimdall Issuing CA, O=Plant', '0A1B', 'AB12CD34EF', 'Kiosk workstation']) expect(subject).toContain(fact)
    expect(wrapper.get('[data-testid="certificate-validity"]').text()).toMatch(/Valid to.*in \d+ days/s)
    expect(wrapper.get('[data-testid="certificate-chain"]').findAll('li').map(li => li.attributes('data-role'))).toEqual(['certificate', 'issuing-ca', 'anchor'])
    expect(wrapper.get('[data-testid="certificate-revocation"]').text()).toContain('Not revoked.')
    const binding = wrapper.get('[data-testid="certificate-binding"]').text()
    expect(binding).toMatch(/Directory OU\s*OU=Line01,DC=factory/)
    expect(hrefs()).toEqual(expect.arrayContaining(['/dashboard/clients/pc-1', '/dashboard/organizations/org-1', '/dashboard/admin/pki', '/api/v1/certificatemanagement/crl']))

    await wrapper.get('[data-testid="certificate-revoke"]').trigger('click')
    await wrapper.get('[data-testid="certificate-revoke-reason"]').setValue('KeyCompromise')
    await wrapper.get('[data-confirm-yes]').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(`/api/pki/certificates/${CERT}/revoke`, { method: 'POST', body: { reason: 'KeyCompromise' } })
    expect(wrapper.get('[data-testid="certificate-state"]').text()).toBe('Revoked')
    expect(wrapper.get('[data-testid="certificate-revocation"]').text()).toMatch(/Reason\s*Key compromise.*By\s*Admin/s)
    expect(wrapper.find('[data-testid="certificate-revoke"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('resolves a thumbprint; shows a revoked certificate; unknown is "not found"', async () => {
    const revoked = await page('ff00')
    expect(revoked.wrapper.get('[data-testid="certificate-title"]').text()).toBe('anna@plant.org')
    expect(revoked.wrapper.get('[data-testid="certificate-state"]').text()).toBe('Revoked')
    expect(revoked.wrapper.get('[data-testid="certificate-binding"]').text()).toContain('Not bound to a client PC')
    revoked.wrapper.unmount()
    const missing = await page('nope')
    expect(missing.wrapper.get('[data-page-state]').attributes('data-page-state')).toBe('not-found')
    missing.wrapper.unmount()
  })

  it('a role without IT administration gets a notice and nothing is requested', async () => {
    session.role = 'plant_director'
    const { wrapper } = await page(CERT)
    expect(wrapper.get('[data-testid="certificate-forbidden"]').exists()).toBe(true)
    expect(fetchMock.mock.calls.some(([url]) => /^\/api\/(pki|v1\/certificatemanagement)/.test(String(url)))).toBe(false)
    wrapper.unmount()
  })
})

describe('routes, breadcrumbs and links from the lists', () => {
  const source = (file: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app', file), 'utf-8')

  it('the new routes have a skeleton shape and a readable breadcrumb', () => {
    for (const route of ['/dashboard/tickets/templates/abc', '/dashboard/analytics/alert-rules/abc', '/dashboard/admin/pki/certificates/abc', '/dashboard/plugins', '/dashboard/scripts/access-requests']) {
      expect(isRegisteredSkeletonRoute(route), route).toBe(true)
    }
    const trail = buildBreadcrumbTrail('/dashboard/analytics/alert-rules/aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee', { '/dashboard/analytics/alert-rules/aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee': 'Spindle vibration high' }, { '/dashboard/analytics': 'Fleet Analytics' })
    expect(trail.map(l => l.title)).toEqual(['Home', 'Dashboard', 'Fleet Analytics', 'Alert Rules', 'Spindle vibration high'])
  })

  it('the lists link to the pages, and the in-between routes lead back to their list', () => {
    expect(source('pages/dashboard/tickets/templates/index.vue')).toMatch(/:to="`\/dashboard\/tickets\/templates\/\$\{encodeURIComponent\(tmpl\.id \|\| tmpl\.errorCode\)\}`"/)
    expect(source('pages/dashboard/tickets/templates/index.vue')).toMatch(/route\.query\?\.edit/)
    expect(source('components/analytics/AlertRulesManager.vue')).toMatch(/:to="`\/dashboard\/analytics\/alert-rules\/\$\{encodeURIComponent\(rule\.id\)\}`"/)
    expect(source('components/pki/IssuedCertificatesPanel.vue')).toMatch(/:to="`\/dashboard\/admin\/pki\/certificates\/\$\{encodeURIComponent\(c\.id\)\}`"/)
    expect(source('pages/dashboard/clients/[id].vue')).toMatch(/\/dashboard\/admin\/pki\/certificates\/\$\{encodeURIComponent\(String\(item\.value\)\)\}/)
    expect(source('pages/dashboard/analytics/alert-rules/index.vue')).toMatch(/navigateTo\(\{ path: '\/dashboard\/analytics', query: \{ tab: 'rules-alerts' \} \}/)
    expect(source('pages/dashboard/admin/pki/certificates/index.vue')).toMatch(/navigateTo\('\/dashboard\/admin\/pki'/)
    expect(source('pages/dashboard/analytics/index.vue')).toMatch(/useTabQuery<AnalyticsTab>/)
  })
})
