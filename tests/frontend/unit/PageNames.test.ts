import fs from 'node:fs'
import path from 'node:path'
import { describe, it, expect } from 'vitest'
import { navMenu, navMenuBottom, navTitles } from '~/constants/menus'
import { buildBreadcrumbTrail } from '~/composables/usePageBreadcrumb'
import { translate } from '~/composables/useAppI18n'

/**
 * One concise name per page (owner request 2026-11-26): the sidebar entry, the page's heading, the breadcrumb and the
 * browser tab title say the same thing. The sidebar (`constants/menus.ts`) is the one definition; the layout header
 * builds the breadcrumb and the tab title from it (`navTitles`), and every page's heading repeats it. A translated page
 * repeats it through the entry's message key (`t('nav.items.<key>')`), whose English text is the sidebar name.
 */
const webDir = path.resolve(__dirname, '../../../src/frontend/web/app')
const links = () => [...navMenu.flatMap(g => g.items), ...navMenuBottom]
  .filter((i: any) => typeof i.link === 'string' && i.link.startsWith('/dashboard'))
  .map((i: any) => ({ link: i.link as string, title: i.title as string, key: i.key as string }))

/** The file holding the page's heading: the route's page, or the component the page renders it from. */
function headingSource(link: string): string {
  if (link === '/dashboard') return path.join(webDir, 'pages/dashboard/overview.vue')
  if (link === '/dashboard/templates') return path.join(webDir, 'components/templates/TemplateVisualEditor.vue')
  const base = path.join(webDir, 'pages', link)
  return fs.existsSync(`${base}.vue`) ? `${base}.vue` : path.join(base, 'index.vue')
}

/**
 * The page's main heading in English: its `<PageHeader title="…">` or `:title="t('nav.items.…')"`, else the text of its
 * first `<h1>` (literal, or `{{ t('nav.items.…') }}`). A message key reads as its English text.
 */
function heading(file: string): string | null {
  const source = fs.readFileSync(file, 'utf8')
  const keyed = (text: string) => text.replace(/\{\{\s*t\('(nav\.items\.\w+)'\)\s*\}\}/g, (_, key: string) => translate('en', key))
  const translated = source.match(/<PageHeader[^>]*\s:title="t\('(nav\.items\.\w+)'\)"/)
  if (translated) return translate('en', translated[1]!)
  const header = source.match(/<PageHeader[^>]*\stitle="([^"]+)"/)
  if (header) return header[1]!
  const h1 = source.match(/<h1[^>]*>([\s\S]*?)<\/h1>/)
  if (!h1) return null
  return keyed(h1[1]!).replace(/<[^>]+>/g, ' ').replace(/&amp;/g, '&').replace(/\s+/g, ' ').trim()
}

describe('page names', () => {
  it.each(links())('$link: the heading is the sidebar name "$title"', ({ link, title }) => {
    expect(heading(headingSource(link))).toBe(title)
  })

  it.each(links())('$link: the breadcrumb ends with the sidebar name', ({ link, title }) => {
    expect(buildBreadcrumbTrail(link, {}, navTitles()).at(-1)?.title).toBe(title)
  })

  it.each(links())('$link: the entry has a message key whose English text is the sidebar name', ({ title, key }) => {
    expect(key, title).toBeTruthy()
    expect(translate('en', `nav.items.${key}`)).toBe(title)
  })

  it('the breadcrumb and tab names follow the language: Hungarian names with a translator', () => {
    const hu = (key: string) => translate('hu', key)
    expect(buildBreadcrumbTrail('/dashboard/tickets', {}, navTitles(hu)).at(-1)?.title).toBe('Hibajegyek')
    const words = { home: hu('nav.crumbs.home'), details: hu('nav.crumbs.details'), segments: { new: hu('nav.crumbs.new') } }
    expect(buildBreadcrumbTrail('/dashboard/inventory/suppliers', {}, navTitles(hu), words).map(l => l.title))
      .toEqual(['Kezdőlap', 'Irányítópult', 'Készlet', 'Beszállítók'])
    expect(buildBreadcrumbTrail('/dashboard/tickets/new', {}, navTitles(hu), words).at(-1)?.title).toBe('Új')
    expect(buildBreadcrumbTrail('/dashboard/tickets/42', {}, navTitles(hu), words).at(-1)?.title).toBe('Részletek')
  })

  it('names are concise: at most three words, no filler', () => {
    for (const { title } of links()) {
      expect(title.split(/\s+/).length, title).toBeLessThanOrEqual(3)
      expect(title, title).not.toMatch(/\b(Management|Overview)\b/)
    }
  })

  it('the layout header takes the breadcrumb and tab names from the sidebar definition', () => {
    const header = fs.readFileSync(path.join(webDir, 'components/layout/Header.vue'), 'utf8')
    expect(header).toMatch(/navTitles\(t\)/)
  })
})
