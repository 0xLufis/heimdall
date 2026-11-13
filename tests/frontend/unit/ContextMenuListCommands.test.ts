import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import GlobalContextMenu from '~/components/common/GlobalContextMenu.vue'
import MachineGroupTreeNode from '~/components/tickets/MachineGroupTreeNode.vue'
import { useGlobalContextMenu } from '~/composables/useGlobalContextMenu'
import { contextBadge, contextCommands, listItemContext } from '~/utils/contextMenuActions'
import { getContextData } from '~/utils/contextMenuDirective'

// Secondary lists (machine groups, security groups, alert rules, templates, spare-part policies,
// delegations) bind their rows with in-page commands; the global menu shows and runs them.
const menu = useGlobalContextMenu()

beforeEach(() => menu.closeContextMenu())
afterEach(() => { document.body.innerHTML = '' })

describe('in-page context commands', () => {
  it('orders destructive commands last, drops disabled ones and labels the kind', () => {
    const data = listItemContext('Alert rule', { id: 'r-1', name: 'Spindle temp' }, [
      { id: 'delete', label: 'Delete', danger: true, run: () => {} },
      { id: 'hidden', label: 'Hidden', disabled: true, run: () => {} },
      { id: 'toggle', label: 'Disable', run: () => {} }
    ])
    expect(contextCommands(data).map(c => c.id)).toEqual(['toggle', 'delete'])
    expect(contextBadge(data)).toBe('ALERT RULE')
  })

  it('the global menu lists the commands of the entity and runs the chosen one', async () => {
    const run = vi.fn()
    mount(GlobalContextMenu, { attachTo: document.body })
    menu.openContextMenu(new MouseEvent('contextmenu', { clientX: 10, clientY: 10 }),
      listItemContext('Machine group', { id: 'g-1', name: 'Line 06' }, [{ id: 'edit', label: 'Edit Group', icon: 'edit', run }]))
    await flushPromises()
    const button = document.querySelector<HTMLButtonElement>('[data-context-command="edit"]')!
    expect(button.textContent).toContain('Edit Group')
    button.click()
    await flushPromises()
    expect(run).toHaveBeenCalledOnce()
    expect(menu.isOpen.value).toBe(false)
  })

  it('a machine group row carries add / edit / delete for the right-click menu', async () => {
    const group = { id: 'g-1', name: 'Line 06', parentId: null, machineIds: [] }
    const wrapper = mount(MachineGroupTreeNode, { props: { group, childrenByParent: new Map(), depth: 0 } })
    const row = wrapper.find('[data-group-id="g-1"]').element
    const data = getContextData(row)!
    expect(data.entityName).toBe('Line 06')
    expect(data.commands!.map(c => c.id)).toEqual(['add-sub-group', 'edit', 'delete'])
    data.commands!.find(c => c.id === 'delete')!.run()
    expect(wrapper.emitted('delete')?.[0]).toEqual([group])
  })
})
