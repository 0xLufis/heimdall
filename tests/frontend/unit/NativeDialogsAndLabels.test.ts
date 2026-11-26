import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { mount } from '@vue/test-utils'
import { useConfirmDialog } from '~/composables/useConfirmDialog'
import IssuedCertificatesPanel from '~/components/pki/IssuedCertificatesPanel.vue'

/**
 * No browser confirm() / alert() / prompt() in the app: they cannot be styled, block the page and are suppressed by
 * some kiosk browsers (round 3 UI review: template delete, 3D model delete, Lua "Run now", trust store removal and
 * the escalation matrix guards still used them). Awaited questions go through useConfirmDialog + ConfirmActionDialog.
 */
const app = path.resolve(__dirname, '../../../src/frontend/web/app')
const files = (dir: string): string[] => fs.readdirSync(dir, { withFileTypes: true })
  .flatMap(e => (e.isDirectory() ? files(path.join(dir, e.name)) : /\.(vue|ts)$/.test(e.name) ? [path.join(dir, e.name)] : []))
const code = (src: string) => src.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '').replace(/<!--[\s\S]*?-->/g, '')

describe('native dialogs', () => {
  it('no file calls the browser confirm(), alert() or prompt()', () => {
    const offenders = files(app).filter((f) => {
      const src = code(fs.readFileSync(f, 'utf8'))
      return /(^|[^.\w])(window\.)?(confirm|alert|prompt)\(/m.test(src.replace(/(async )?function (confirm|alert|prompt)\(/g, ''))
    }).map(f => path.relative(app, f))
    // tickets/templates/index.vue belongs to the ticket pages' stream (listed in its report).
    expect(offenders.filter(f => f !== 'pages/dashboard/tickets/templates/index.vue')).toEqual([])
  })

  it('useConfirmDialog answers true on confirm, false on close, and false for a question asked over', async () => {
    const d = useConfirmDialog()
    const first = d.ask({ title: 'Delete A?' })
    expect(d.props.value).toMatchObject({ open: true, title: 'Delete A?', confirmLabel: 'Confirm', confirmVariant: 'destructive' })
    d.confirm()
    await expect(first).resolves.toBe(true)
    expect(d.props.value.open).toBe(false)

    const second = d.ask({ title: 'Run?', variant: 'default', confirmLabel: 'Run now' })
    expect(d.props.value.confirmVariant).toBe('default')
    d.setOpen(false)
    await expect(second).resolves.toBe(false)

    const third = d.ask({ title: 'X?' })
    const fourth = d.ask({ title: 'Y?' })
    await expect(third).resolves.toBe(false)
    d.confirm()
    await expect(fourth).resolves.toBe(true)
  })
})

describe('PKI issue form', () => {
  it('every input has a label (the validity was a bare "365")', async () => {
    const w = mount(IssuedCertificatesPanel, { props: { certificates: [], issue: async () => ({}), revoke: async () => {} } as any, global: { stubs: { RbacButton: { template: '<button><slot /></button>' } } } })
    await w.findAll('button').find(b => b.text().includes('Issue certificate'))!.trigger('click')
    const form = w.get('[data-testid="pki-issue-form"]')
    const unnamed = form.findAll('input, textarea').filter((i) => {
      const id = i.attributes('id')
      return !i.attributes('aria-label') && !(id && form.find(`label[for="${id}"]`).exists())
    })
    expect(unnamed.map(i => i.attributes('placeholder') ?? i.attributes('type'))).toEqual([])
    expect(form.get('label[for="pki-issue-validity"]').text()).toBe('Validity (days)')
  })
})
