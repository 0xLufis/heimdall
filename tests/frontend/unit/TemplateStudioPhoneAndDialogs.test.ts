import { describe, it, expect, vi, beforeEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { mount, flushPromises } from '@vue/test-utils'
import { computed, defineComponent, h, ref } from 'vue'
import TemplateFieldRenderer from '@/components/templates/TemplateFieldRenderer.vue'
import type { GenericTemplate } from '@/types/templates'

/**
 * Template studio (round 3 UI review): below `lg` one panel at a time behind tabs (the stacked panels were 0 px high
 * at 420 px), create and delete through real dialogs (no native confirm), distinct type chips, number limits only
 * when set and with their unit.
 */
// The studio asks `(min-width: 1024px)` through vueuse's useMediaQuery, which reads window.matchMedia (jsdom has
// none; vueuse would then assume its 1280 px server width).
const media = { wide: false }
vi.stubGlobal('matchMedia', (query: string) => ({
  matches: /min-width: 1024px/.test(query) ? media.wide : false, media: query,
  addEventListener: () => {}, removeEventListener: () => {}, addListener: () => {}, removeListener: () => {}
}))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), warning: vi.fn() }) }))

const tpl: GenericTemplate = {
  id: 'tpl-1', templateType: 'component', code: 'CMP-NOZ-01', name: 'Nozzle recipe', description: '', category: 'General', icon: 'Cpu',
  version: '1.0.0', tags: [], schema: [{ key: 'nozzle_diameter_mm', label: 'Nozzle diameter', fieldType: 'number', unit: 'mm' }], defaultValues: {}, isActive: true
} as GenericTemplate
const deleteTemplate = vi.fn(async () => true)
const activeTemplateId = ref<string | null>(null)
vi.mock('~/composables/useGenericTemplates', () => ({
  useGenericTemplates: () => ({
    templates: ref([tpl]),
    templateTypes: ref([{ type: 'machine', label: 'Machine & Production Station', icon: 'Factory' }, { type: 'component', label: 'Machine Component', icon: 'Cpu' }]),
    activeTemplateId,
    activeTemplate: computed(() => (activeTemplateId.value ? tpl : null)),
    effectiveResolution: ref(null),
    isLoading: ref(false),
    isSaving: ref(false),
    error: ref(null),
    selectedTypeFilter: ref('all'),
    selectedCategoryFilter: ref('all'),
    searchQuery: ref(''),
    filteredTemplates: ref([tpl]),
    fetchTemplates: vi.fn(async () => {}),
    fetchTemplateTypes: vi.fn(async () => {}),
    selectTemplate: vi.fn(async (t: GenericTemplate) => { activeTemplateId.value = t.id }),
    createTemplate: vi.fn(),
    updateTemplate: vi.fn(),
    deleteTemplate,
    deriveTemplate: vi.fn(),
    instantiateTemplate: vi.fn(),
    exportTemplateAsJson: vi.fn(() => '{}'),
    parseImportedJson: vi.fn()
  })
}))
vi.mock('~/components/common/ConfirmActionDialog.vue', () => ({
  default: defineComponent({
    name: 'ConfirmActionDialog', props: ['open', 'title'], emits: ['update:open', 'confirm'],
    setup: (p, { emit }) => () => (p.open ? h('div', { 'data-confirm': p.title }, [h('button', { 'data-yes': '', onClick: () => emit('confirm') }, 'yes')]) : null)
  })
}))
const dialogStubs = {
  Dialog: defineComponent({ props: ['open'], setup: (p, { slots }) => () => (p.open ? h('div', { 'data-dialog': '' }, slots.default?.()) : null) }),
  DialogContent: { template: '<div><slot /></div>' },
  DialogHeader: { template: '<div><slot /></div>' },
  DialogTitle: { template: '<h2><slot /></h2>' },
  DialogDescription: { template: '<p><slot /></p>' },
  DialogFooter: { template: '<div><slot /></div>' }
}

const mountStudio = async () => {
  const Editor = (await import('@/components/templates/TemplateVisualEditor.vue')).default
  const wrapper = mount(Editor, { global: { stubs: dialogStubs }, attachTo: document.body })
  await flushPromises()
  return wrapper
}
const hidden = (w: any, id: string) => w.get(`[data-testid="template-panel-${id}"]`).classes().includes('hidden')

beforeEach(() => {
  media.wide = false
  activeTemplateId.value = null
  deleteTemplate.mockClear()
})

describe('template studio on a phone', () => {
  it('shows one panel at a time behind List | Designer | Sandbox tabs, inside a pane with its own height', { timeout: 30000 }, async () => {
    const w = await mountStudio()
    expect(w.findAll('[data-panel-tab]').map(t => t.text())).toEqual(['List', 'Designer', 'Sandbox'])
    expect([hidden(w, 'library'), hidden(w, 'designer'), hidden(w, 'sandbox')]).toEqual([false, true, true])
    // The height sits on a wrapper: the splitter group's inline `height: 100%` beat a class on the group itself.
    expect(w.get('[data-testid="template-studio-pane"]').classes()).toContain('max-lg:h-[calc(100dvh-8rem)]')
    await w.get('[data-panel-tab="sandbox"]').trigger('click')
    expect([hidden(w, 'library'), hidden(w, 'designer'), hidden(w, 'sandbox')]).toEqual([true, true, false])
    // Picking a template in the list goes on to its designer.
    await w.get('[data-panel-tab="library"]').trigger('click')
    await w.get('[data-testid="template-panel-library"]').findAll('.cursor-pointer').find(e => e.text().includes('Nozzle recipe'))!.trigger('click')
    await flushPromises()
    expect(hidden(w, 'designer')).toBe(false)
    w.unmount()
  })

  it('shows all three panels side by side on a wide screen', { timeout: 30000 }, async () => {
    media.wide = true
    const w = await mountStudio()
    expect([hidden(w, 'library'), hidden(w, 'designer'), hidden(w, 'sandbox')]).toEqual([false, false, false])
    w.unmount()
  })

  it('names the type chips apart ("Machine" was there twice)', { timeout: 30000 }, async () => {
    const w = await mountStudio()
    const chips = w.get('[data-testid="template-panel-library"]').findAll('button[title]').map(b => b.text())
    expect(chips).toEqual(['Stations', 'Components'])
    w.unmount()
  })
})

describe('template studio dialogs', () => {
  it('creates in a dialog with labelled inputs and an empty name (a placeholder, not a value)', { timeout: 30000 }, async () => {
    const w = await mountStudio()
    await w.findAll('button').find(b => b.text() === 'New template')!.trigger('click')
    const dialog = w.get('[data-dialog]')
    const name = dialog.get('#tpl-new-name')
    expect((name.element as HTMLInputElement).value).toBe('')
    expect(name.attributes('placeholder')).toMatch(/^e\.g\./)
    expect(dialog.get('label[for="tpl-new-name"]').text()).toBe('Name')
    expect(dialog.get('[data-testid="template-create-submit"]').attributes('disabled')).toBeDefined()
    w.unmount()
  })

  it('deletes after the in-app confirmation, never the browser confirm()', { timeout: 30000 }, async () => {
    const native = vi.spyOn(window, 'confirm')
    activeTemplateId.value = 'tpl-1'
    const w = await mountStudio()
    await w.findAll('button').find(b => /Delete/.test(b.text()) || b.attributes('title')?.startsWith('Delete'))!.trigger('click')
    expect(native).not.toHaveBeenCalled()
    expect(deleteTemplate).not.toHaveBeenCalled()
    expect(w.get('[data-confirm]').attributes('data-confirm')).toBe('Delete template "Nozzle recipe" (CMP-NOZ-01)?')
    await w.get('[data-yes]').trigger('click')
    await flushPromises()
    expect(deleteTemplate).toHaveBeenCalledWith('tpl-1')
    w.unmount()
  })

  it('has no native confirm() left in the studio', () => {
    const src = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/app/components/templates/TemplateVisualEditor.vue'), 'utf8')
    expect(src).not.toMatch(/[^.\w]confirm\(/)
  })
})

describe('number field limits', () => {
  it('prints only the limits that are set, with the unit', () => {
    const none = mount(TemplateFieldRenderer, { props: { field: { key: 'a', label: 'A', fieldType: 'number', unit: 'bar', min: null, max: null } as any, modelValue: 1 } })
    expect(none.find('[data-field-limits]').exists()).toBe(false)
    expect(none.text()).not.toContain('Min:')
    const max = mount(TemplateFieldRenderer, { props: { field: { key: 'b', label: 'B', fieldType: 'number', unit: 'bar', max: 6 } as any, modelValue: 1 } })
    expect(max.get('[data-field-limits]').text()).toBe('Max: 6 bar')
  })
})
