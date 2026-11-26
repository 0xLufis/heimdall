import { describe, it, expect, vi, afterEach } from 'vitest'
import { nextTick, ref } from 'vue'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { useTicketPages, TICKET_SERVER_PAGING_THRESHOLD } from '~/composables/useTicketPages'

// Large datasets: the ticket list and each kanban column read server pages; small ones keep slicing
// the full list (no requests at all).
const flush = async () => { for (let i = 0; i < 5; i++) await nextTick(); await new Promise(r => setTimeout(r, 0)) }

afterEach(() => vi.unstubAllGlobals())

describe('useTicketPages', () => {
  it('requests nothing while disabled, then pages with the filters and appends on loadMore', async () => {
    const calls: any[] = []
    vi.stubGlobal('$fetch', vi.fn(async (_url: string, opts: any) => {
      calls.push(opts.params)
      return opts.params.cursor
        ? { items: [{ id: 't3' }], nextCursor: null, total: 3, countsByStatus: { Closed: 3 }, pagedBy: 'backend' }
        : { items: [{ id: 't1' }, { id: 't2' }], nextCursor: 'k', total: 3, countsByStatus: { Closed: 3, Open: 1 }, pagedBy: 'backend' }
    }))
    const enabled = ref(false)
    const pages = useTicketPages(() => ({ status: 'Closed', priority: 'all' }), { pageSize: 25, enabled })
    await flush()
    expect(calls).toHaveLength(0)

    enabled.value = true
    await flush()
    expect(calls[0]).toMatchObject({ limit: 25, status: 'Closed', priority: undefined })
    expect(pages.items.value.map(t => t.id)).toEqual(['t1', 't2'])
    expect(pages.remaining.value).toBe(1)
    expect(pages.countsByStatus.value).toEqual({ Closed: 3, Open: 1 })

    await pages.loadMore()
    expect(calls[1]).toMatchObject({ cursor: 'k', limit: 25 })
    expect(pages.items.value.map(t => t.id)).toEqual(['t1', 't2', 't3'])
    expect(pages.remaining.value).toBe(0)
  })

  it('the tickets page pages only large, unfiltered lists; list and kanban take the flag', () => {
    expect(TICKET_SERVER_PAGING_THRESHOLD).toBeGreaterThan(229) // the enterprise dataset keeps the full-list behaviour
    const web = resolve(__dirname, '../../../src/frontend/web')
    const page = readFileSync(resolve(web, 'app/pages/dashboard/tickets/index.vue'), 'utf8')
    expect(page).toMatch(/tickets\.value\.length > TICKET_SERVER_PAGING_THRESHOLD/)
    expect(page.match(/:paged="serverPaging"/g)).toHaveLength(2)
    const board = readFileSync(resolve(web, 'app/components/tickets/TicketKanbanBoard.vue'), 'utf8')
    expect(board).toMatch(/useTicketPages\(\s*\(\) => \(\{ status: col\.id, q: serverSearch\.value\.trim\(\) \|\| undefined \}\)/)
    expect(board).toMatch(/serverColumns\[colId\]\.countsByStatus\.value\[colId\]/)
  })
})
