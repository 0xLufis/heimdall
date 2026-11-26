import { describe, it, expect, vi } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { mount, flushPromises } from '@vue/test-utils'
import { ref, nextTick } from 'vue'

/**
 * The app's toaster follows the colour mode (it was always light: a white toast on the dark UI) and sits at the
 * bottom right, where it covers neither the page header's actions nor the header of an open sheet (round 3 UI review).
 */
const mode = ref('dark')
vi.stubGlobal('useColorMode', () => mode)

describe('Toaster', () => {
  it('passes the resolved colour mode as the sonner theme', async () => {
    const { toast } = await import('vue-sonner')
    const Toaster = (await import('~/components/ui/sonner/Sonner.vue')).default
    const wrapper = mount(Toaster, { attachTo: document.body })
    toast('hello')
    await flushPromises()
    await nextTick()
    const list = () => document.querySelector('[data-sonner-toaster]')
    expect(list()?.getAttribute('data-sonner-theme')).toBe('dark')
    mode.value = 'light'
    await nextTick()
    expect(list()?.getAttribute('data-sonner-theme')).toBe('light')
    wrapper.unmount()
  })

  it('is placed bottom right with a bottom offset on phones, not top right', () => {
    const app = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/app.vue'), 'utf8')
    expect(app).toMatch(/<Toaster[^>]*position="bottom-right"/s)
    expect(app).toMatch(/:mobileOffset="\{ bottom:/)
    expect(app).not.toContain('top-right')
  })
})
