import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import TaskBoardNav from '~/components/tasks/TaskBoardNav.vue'

/**
 * UI review r10 (r8 E5 not fixed; B6 "100 tasks"): the task board has one view switch (Board | List | Overview), not
 * "Board | Overview" next to "Board | List"; each board column scrolls inside itself.
 */
const stubs = { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } }
const page = () => readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/tasks/index.vue'), 'utf8')

describe('task board view switch', () => {
  it('on the board: Board and List switch in place, Overview is a link', async () => {
    const wrapper = mount(TaskBoardNav, { props: { current: 'board', inPlace: true }, global: { stubs } })
    expect(wrapper.findAll('[data-testid^="task-board-nav-"]').map(e => e.text())).toEqual(['Board', 'List', 'Overview'])
    expect(wrapper.get('[data-testid="task-board-nav-board"]').attributes('aria-pressed')).toBe('true')
    await wrapper.get('[data-testid="task-board-nav-list"]').trigger('click')
    expect(wrapper.emitted('update:view')?.at(-1)).toEqual(['list'])
    expect(wrapper.get('[data-testid="task-board-nav-overview"]').attributes('href')).toBe('/dashboard/tasks/overview')
  })

  it('on the overview: three links, the board ones naming their layout', () => {
    const wrapper = mount(TaskBoardNav, { props: { current: 'overview' }, global: { stubs } })
    expect(wrapper.get('[data-testid="task-board-nav-board"]').attributes('href')).toBe('/dashboard/tasks?view=board')
    expect(wrapper.get('[data-testid="task-board-nav-list"]').attributes('href')).toBe('/dashboard/tasks?view=list')
  })

  it('the board page has no second Board/List toggle', () => {
    const src = page()
    expect(src).not.toContain('VIEW_OPTIONS')
    expect(src).toContain('<TaskBoardNav :current="prefs.view" in-place')
  })
})

describe('board columns scroll on their own', () => {
  it('a column is capped at the viewport and its card list scrolls', () => {
    const src = page()
    expect(src).toMatch(/flex flex-col md:max-h-\[calc\(100dvh-13rem\)\]/)
    expect(src).toMatch(/<ul class="[^"]*md:overflow-y-auto[^"]*" :data-testid="`task-column-list-\$\{column\.id\}`"/)
  })
})
