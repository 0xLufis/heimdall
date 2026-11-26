import fs from 'node:fs'
import path from 'node:path'
import { describe, it, expect } from 'vitest'
import { navMenu, navMenuBottom, navTitles } from '~/constants/menus'
import { buildBreadcrumbTrail } from '~/composables/usePageBreadcrumb'

/**
 * One concise name per page (owner request 2026-11-26): the sidebar entry, the page's heading, the breadcrumb and the
 * browser tab title say the same thing. The sidebar (`constants/menus.ts`) is the one definition; the layout header
 * builds the breadcrumb and the tab title from it (`navTitles`), and every page's heading repeats it.
 */
const webDir = path.resolve(__dirname, '../../../src/frontend/web/app')
const links = () => [...navMenu.flatMap(g => g.items), ...navMenuBottom]
  .filter((i: any) => typeof i.link === 'string' && i.link.startsWith('/dashboard'))
  .map((i: any) => ({ link: i.link as string, title: i.title as string }))

/** The file holding the page's heading: the route's page, or the component the page renders it from. */
function headingSource(link: string): string {
  if (link === '/dashboard') return path.join(webDir, 'pages/dashboard/overview.vue')
  if (link === '/dashboard/templates') return path.join(webDir, 'components/templates/TemplateVisualEditor.vue')
  const base = path.join(webDir, 'pages', link)
  return fs.existsSync(`${base}.vue`) ? `${base}.vue` : path.join(base, 'index.vue')
}

/** The page's main heading: its `<PageHeader title="…">`, else the text of its first `<h1>`. */
function heading(file: string): string | null {
  const source = fs.readFileSync(file, 'utf8')
  const header = source.match(/<PageHeader[^>]*\stitle="([^"]+)"/)
  if (header) return header[1]!
  const h1 = source.match(/<h1[^>]*>([\s\S]*?)<\/h1>/)
  if (!h1) return null
  return h1[1]!.replace(/<[^>]+>/g, ' ').replace(/&amp;/g, '&').replace(/\s+/g, ' ').trim()
}

describe('page names', () => {
  it.each(links())('$link: the heading is the sidebar name "$title"', ({ link, title }) => {
    expect(heading(headingSource(link))).toBe(title)
  })

  it.each(links())('$link: the breadcrumb ends with the sidebar name', ({ link, title }) => {
    expect(buildBreadcrumbTrail(link, {}, navTitles()).at(-1)?.title).toBe(title)
  })

  it('names are concise: at most three words, no filler', () => {
    for (const { title } of links()) {
      expect(title.split(/\s+/).length, title).toBeLessThanOrEqual(3)
      expect(title, title).not.toMatch(/\b(Management|Overview)\b/)
    }
  })

  it('the layout header takes the breadcrumb and tab names from the sidebar definition', () => {
    const header = fs.readFileSync(path.join(webDir, 'components/layout/Header.vue'), 'utf8')
    expect(header).toMatch(/navTitles\(\)/)
  })
})
