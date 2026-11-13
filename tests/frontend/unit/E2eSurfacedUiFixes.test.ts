import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import fs from 'node:fs'
import path from 'node:path'
import { defineComponent, h } from 'vue'
import AssetDetailInspector from '../../../src/frontend/web/app/components/inventory/AssetDetailInspector.vue'
import type { InventoryPart } from '../../../src/frontend/web/app/types/inventory'

/**
 * Fixes found by the live e2e run (tests/e2e) that are not e2e-only: the table view had no way to the
 * full asset record, the claims sandbox showed how many rules matched but not which, and a cold dev
 * server reloaded the browser mid-navigation when Vite discovered a lazily imported dependency.
 */

const webRoot = path.resolve(__dirname, '../../../src/frontend/web')
const read = (rel: string) => fs.readFileSync(path.join(webRoot, rel), 'utf-8')

const NuxtLinkStub = defineComponent({
  props: { to: { type: String, required: true } },
  setup(props, { slots, attrs }) {
    return () => h('a', { ...attrs, href: props.to }, slots.default?.())
  }
})

const part: InventoryPart = {
  id: '3f2b6c1e-8a7d-4e5f-9c0b-1a2b3c4d5e6f',
  customIdentifier: 'IPC-1001',
  name: 'Beckhoff CX5140 Modular Controller IPC',
  category: 'Hardware',
  trackingType: 'serialized',
  condition: 'new',
  operationalState: 'working',
  manufacturer: { name: 'Beckhoff Automation' },
  owner: { type: 'organization', id: 'org-root', name: 'Heimdall Manufacturing Org' },
  location: 'Warehouse Central / Rack 2',
  priceEur: 2850,
  estimatedResellPriceEur: 2850,
  quantity: 1,
  minQuantity: 1,
  stockAlertStatus: 'optimal',
  createdAt: '2026-02-01T00:00:00Z',
  updatedAt: '2026-02-01T00:00:00Z'
}

describe('Asset inspector -> full record', () => {
  it('links the inspected part to its /dashboard/inventory/<id> page', () => {
    const wrapper = mount(AssetDetailInspector, {
      props: { part, currency: 'EUR', exchangeRate: 1 },
      global: { stubs: { NuxtLink: NuxtLinkStub } }
    })
    const link = wrapper.get('[data-testid="inspector-open-record"]')
    expect(link.attributes('href')).toBe(`/dashboard/inventory/${part.id}`)
    expect(link.attributes('aria-label')).toBe('Open full asset record')
  })
})

describe('Security group claims sandbox', () => {
  it('lists the matched rules by display name, not only their count', () => {
    const page = read('app/components/admin/ClaimsEvaluationSandbox.vue')
    const list = page.slice(page.indexOf('data-testid="sandbox-matched-rules"'))
    expect(page).toContain('data-testid="sandbox-matched-rules"')
    expect(list).toMatch(/v-for="m in testResult\.matchedMappings"/)
    expect(list).toMatch(/m\.displayName \|\| m\.groupIdentifier/)
  })
})

describe('Vite dependency pre-bundling (dev)', () => {
  const config = read('nuxt.config.ts')
  const block = config.slice(config.indexOf('optimizeDeps'), config.indexOf(']', config.indexOf('optimizeDeps')))
  const included = [...block.matchAll(/'([^']+)'/g)].map(m => m[1]!)

  it('pre-bundles every bare module the app imports dynamically', () => {
    const dynamic = new Set<string>()
    const walk = (dir: string) => {
      for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name)
        if (entry.isDirectory()) walk(full)
        else if (/\.(vue|ts)$/.test(entry.name)) {
          for (const m of fs.readFileSync(full, 'utf-8').matchAll(/import\(\s*['"]([^'"~./#][^'"]*)['"]\s*\)/g)) dynamic.add(m[1]!)
        }
      }
    }
    walk(path.join(webRoot, 'app'))
    expect(dynamic.size).toBeGreaterThan(0)
    for (const spec of dynamic) expect(included, `${spec} missing from vite.optimizeDeps.include`).toContain(spec)
  })

  it('names only resolvable packages', () => {
    expect(included.length).toBeGreaterThan(5)
    for (const spec of included) {
      const pkg = spec.startsWith('@') ? spec.split('/').slice(0, 2).join('/') : spec.split('/')[0]!
      expect(fs.existsSync(path.join(webRoot, 'node_modules', pkg, 'package.json')), `${pkg} is not installed`).toBe(true)
    }
  })
})
