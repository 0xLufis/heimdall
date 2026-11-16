import { flushPromises, type DOMWrapper, type VueWrapper } from '@vue/test-utils'
import { nextTick } from 'vue'

type AnyWrapper = VueWrapper<any> | DOMWrapper<Element>

/** Click the segment / chip with this exact label inside a `SegmentedControl` or `ChipGroup` matched by `selector`. */
export async function pickChoice(wrapper: AnyWrapper, selector: string, label: string) {
  const group = wrapper.find(selector)
  if (!group.exists()) throw new Error(`no choice control matches ${selector}`)
  const item = group.findAll('button').find(b => b.text().trim() === label)
  if (!item) throw new Error(`${selector} has no option "${label}" (has: ${group.findAll('button').map(b => b.text().trim()).join(', ')})`)
  await item.trigger('click')
  await flushPromises()
}

/**
 * Open the `SearchableSelect` whose trigger matches `selector` and click the option whose text contains `text`.
 * The list is rendered in a portal on `document.body`.
 */
export async function pickSearchable(wrapper: AnyWrapper, selector: string, text: string) {
  const trigger = wrapper.find(selector)
  if (!trigger.exists()) throw new Error(`no searchable select matches ${selector}`)
  await trigger.trigger('click')
  await flushPromises()
  await nextTick()
  const listId = trigger.attributes('aria-controls')
  const rows = Array.from(document.querySelectorAll<HTMLElement>(`[id="${listId}"] [role="option"]`))
  const row = rows.find(r => (r.textContent ?? '').includes(text))
  if (!row) throw new Error(`${selector} has no option containing "${text}" (has: ${rows.map(r => r.textContent?.trim()).join(' | ')})`)
  row.click()
  await flushPromises()
  await nextTick()
}
