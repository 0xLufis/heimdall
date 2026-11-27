import fs from 'node:fs'
import path from 'node:path'
import { describe, it, expect } from 'vitest'
import { en, hu, type MessageTree } from '~/locales'
import { hasMessage } from '~/composables/useAppI18n'
import sameAsEnglish from '~/locales/same-as-english.json'

/**
 * Guards of the translations (docs/guide/TRANSLATION.md):
 * - Hungarian has exactly the English keys, with the same `{parameters}`;
 * - no Hungarian text repeats the English one unless `same-as-english.json` lists it (a forgotten copy reads as done);
 * - every key the app's code names literally exists;
 * - a converted file (it carries the `i18n: every user-visible text` marker) has no hard-coded words left in its
 *   template and no literal toast text in its script.
 */
const webDir = path.resolve(__dirname, '../../../src/frontend/web/app')

type Leaf = string | Record<string, string>
function leaves(tree: MessageTree, prefix = ''): Map<string, Leaf> {
  const out = new Map<string, Leaf>()
  for (const [key, value] of Object.entries(tree)) {
    const full = prefix ? `${prefix}.${key}` : key
    if (typeof value === 'string') out.set(full, value)
    else if (typeof (value as { other?: unknown }).other === 'string') out.set(full, value as Record<string, string>)
    else for (const [k, v] of leaves(value as MessageTree, full)) out.set(k, v)
  }
  return out
}

const enLeaves = leaves(en as unknown as MessageTree)
const huLeaves = leaves(hu)
const texts = (leaf: Leaf) => (typeof leaf === 'string' ? [leaf] : Object.values(leaf))
const params = (leaf: Leaf) => [...new Set(texts(leaf).flatMap(t => [...t.matchAll(/\{(\w+)\}/g)].map(m => m[1])))].sort()

function sourceFiles(dir: string, out: string[] = []): string[] {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) sourceFiles(full, out)
    else if (/\.(vue|ts)$/.test(entry.name)) out.push(full)
  }
  return out
}
const sources = sourceFiles(webDir)
const rel = (file: string) => path.relative(webDir, file)

describe('locale files', () => {
  it('Hungarian has every English key and no other', () => {
    const missing = [...enLeaves.keys()].filter(k => !huLeaves.has(k))
    const extra = [...huLeaves.keys()].filter(k => !enLeaves.has(k))
    expect({ missing, extra }).toEqual({ missing: [], extra: [] })
  })

  it('Hungarian texts use the same {parameters} as English', () => {
    const differing = [...enLeaves].filter(([k, v]) => huLeaves.has(k) && params(v).join() !== params(huLeaves.get(k)!).join()).map(([k]) => k)
    expect(differing).toEqual([])
  })

  it('no Hungarian text repeats the English one unless listed as intentionally the same', () => {
    const allowed = new Set(Object.entries(sameAsEnglish as Record<string, string[] | string>)
      .filter(([area]) => !area.startsWith('_'))
      .flatMap(([area, keys]) => (keys as string[]).map(k => `${area}.${k}`)))
    const copied = [...enLeaves]
      .filter(([k, v]) => huLeaves.has(k) && texts(v).join('|') === texts(huLeaves.get(k)!).join('|') && !allowed.has(k))
      .map(([k]) => k)
    expect(copied).toEqual([])
    const stale = [...allowed].filter(k => !enLeaves.has(k))
    expect(stale, 'same-as-english.json lists keys that do not exist').toEqual([])
  })

  it('every message key the code names literally exists in English', () => {
    const unknown: string[] = []
    for (const file of sources) {
      const source = fs.readFileSync(file, 'utf8')
      for (const m of source.matchAll(/(?<![\w$.])t\(\s*'([a-z][\w]*(?:\.[\w]+)+)'/g)) {
        if (!hasMessage(m[1]!)) unknown.push(`${rel(file)}: ${m[1]}`)
      }
    }
    expect(unknown).toEqual([])
  })
})

/** Words a converted template may still show literally: abbreviations and names that read the same in every language. */
const ALWAYS_ALLOWED = new Set(['QR', 'ID', 'SLA', 'PLC', 'OK', 'Heimdall', 'MTTR', 'MTBF', 'CSV', 'PDF', 'URL', 'Lua', 'PNG', 'SVG'])

const MARKER = 'i18n: every user-visible text'

/** Literal words in a template: text between tags and translatable attributes, without bindings and comments. */
function hardcodedTemplateText(source: string): string[] {
  const allowLine = source.match(/i18n-allow:([^\n]*)/)
  const allowed = new Set([...ALWAYS_ALLOWED, ...(allowLine ? allowLine[1]!.split(',').map(s => s.trim()).filter(Boolean) : [])])
  const template = source.match(/<template>([\s\S]*)<\/template>/)?.[1] ?? ''
  const found: string[] = []
  const check = (text: string) => {
    const words = text.match(/[A-Za-zÀ-ž][A-Za-zÀ-ž'-]+/g) ?? []
    const left = words.filter(w => !allowed.has(w))
    if (left.length) found.push(text.trim().replace(/\s+/g, ' ').slice(0, 80))
  }
  const stripped = template.replace(/<!--[\s\S]*?-->/g, '').replace(/&[a-z]+;|&#\d+;/g, ' ')
  for (const m of stripped.matchAll(/\s(?:placeholder|title|label|aria-label|alt|description|empty-text|empty|tooltip|caption|entity|noun|next-step|back-label|subtitle|hint|confirm-label|cancel-label)="([^"]*)"/g)) check(m[1]!)
  const textOnly = stripped
    .replace(/\{\{[\s\S]*?\}\}/g, ' ')
    .replace(/<(?:[^>"']|"[^"]*"|'[^']*')*>/g, '\n') // a tag, also with `>` inside a quoted attribute
  for (const line of textOnly.split('\n')) if (line.trim()) check(line)
  return found
}

describe('converted files have no hard-coded text', () => {
  const converted = sources.filter(f => f.endsWith('.vue') && fs.readFileSync(f, 'utf8').includes(MARKER))

  it('the guard sees literal words and ignores bindings', () => {
    expect(hardcodedTemplateText('<template><p>Hello</p><b>{{ t(\'a.b\') }}</b><i :title="x">QR</i></template>')).toEqual(['Hello'])
    expect(hardcodedTemplateText('<template><input placeholder="Search parts"></template>')).toEqual(['Search parts'])
    expect(hardcodedTemplateText('<template><PageState kind="error" entity="supplier" /></template>')).toEqual(['supplier'])
    expect(hardcodedTemplateText('<template><ListEmptyState noun="parts" :next-step="t(\'a.b\')" /></template>')).toEqual(['parts'])
    expect(hardcodedTemplateText('<template><b :disabled="n > 0" @click="save">{{ t(\'a.b\') }}</b></template>')).toEqual([])
  })

  it.each(converted.map(rel))('%s', (file) => {
    const source = fs.readFileSync(path.join(webDir, file), 'utf8')
    expect(hardcodedTemplateText(source)).toEqual([])
    const script = source.match(/<script[^>]*>([\s\S]*?)<\/script>/)?.[1] ?? ''
    expect(script.match(/toast(?:\.\w+)?\(\s*['"`][A-Za-z][^'"`]*['"`]/g) ?? []).toEqual([])
  })
})
