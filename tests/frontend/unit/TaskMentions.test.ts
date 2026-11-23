import { describe, it, expect } from 'vitest'
import {
  MAX_MENTIONS_PER_TEXT, activeMentionQuery, insertMention, mentionHref, mentionSegments, mentionToken, normalizeMentionId,
  normalizeMentionKind, parseMentionFilter, parseMentions, tasksMentioningPath, unresolvedSummary
} from '~/utils/taskMentions'
import type { TaskMention } from '~/utils/taskTracking'

/** The mention grammar `@[label](kind:id)` (mirror of TaskMentions.cs), its rendering segments and the @ picker helpers. */
const M1 = '0f1e2d3c-4b5a-4987-8654-3210fedcba98'
const T1 = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'

describe('mention grammar', () => {
  it('round-trips a token: build, parse, same kind / id / label', () => {
    const token = mentionToken('station', M1, 'Line 1 press')!
    expect(token).toBe(`@[Line 1 press](machine:${M1})`)
    const [parsed] = parseMentions(`Check ${token} today`)
    expect(parsed).toMatchObject({ kind: 'machine', rawKind: 'machine', id: M1, label: 'Line 1 press', token, index: 6 })
    expect(mentionToken(parsed!.kind!, parsed!.id, parsed!.label)).toBe(token)
  })

  it('cleans labels like the server: brackets and line breaks become spaces, empty is the id, 255 at most', () => {
    expect(mentionToken('user', 'u-ada', 'Ada [lead]\nLovelace')).toBe('@[Ada  lead  Lovelace](user:u-ada)')
    expect(mentionToken('user', 'u-ada', '  ')).toBe('@[u-ada](user:u-ada)')
    expect(mentionToken('user', 'u-ada', 'x'.repeat(300))!.length).toBe('@[](user:u-ada)'.length + 255)
    expect(mentionToken('rocket', 'u-ada', 'x')).toBeNull()
    expect(mentionToken('user', 'has space', 'x')).toBeNull()
    expect(mentionToken('user', 'a(b)', 'x')).toBeNull()
  })

  it('does not read a label with nested brackets, but reads a token inside brackets', () => {
    expect(parseMentions(`@[a [b] c](user:u-ada)`)).toEqual([])
    const [inner] = parseMentions(`[see @[Ada](user:u-ada)]`)
    expect(inner).toMatchObject({ kind: 'user', id: 'u-ada', label: 'Ada' })
    // An id never holds brackets or parentheses: the token ends at the first ')'.
    expect(parseMentions(`@[Ada](user:u-(1))`)).toEqual([])
  })

  it('keeps unknown kinds as tokens without a canonical kind; aliases are case-insensitive', () => {
    const [unknown] = parseMentions('@[Mars](planet:4)')
    expect(unknown).toMatchObject({ kind: null, rawKind: 'planet', id: '4' })
    expect(['Station', 'INVENTORY', 'controller', 'team', 'person', 'client-pc', 'machine_group'].map(normalizeMentionKind))
      .toEqual(['machine', 'part', 'client', 'personnel-group', 'user', 'client', 'machine-group'])
    expect(normalizeMentionKind('toString')).toBeNull()
  })

  it('reads at most 50 tokens of one text', () => {
    const text = Array.from({ length: 60 }, (_, i) => `@[u${i}](user:u${i})`).join(' ')
    expect(parseMentions(text)).toHaveLength(MAX_MENTIONS_PER_TEXT)
  })

  it('normalizes ids and the mentions filter like the server', () => {
    expect(normalizeMentionId('machine', M1.toUpperCase())).toBe(M1)
    expect(normalizeMentionId('machine', 'not-a-guid')).toBeNull()
    expect(normalizeMentionId('user', ' u-ada ')).toBe('u-ada')
    expect(parseMentionFilter(`station:${M1.toUpperCase()}`)).toEqual({ kind: 'machine', id: M1 })
    expect(parseMentionFilter('planet:1')).toBeNull()
    expect(parseMentionFilter('machine:1')).toBeNull()
    expect(parseMentionFilter(':x')).toBeNull()
    expect(tasksMentioningPath('machine', M1)).toBe(`/dashboard/tasks?mentions=machine%3A${M1}`)
  })

  it('links every kind to its page (entityLinks)', () => {
    expect(mentionHref('user', 'u-ada')).toBe('/dashboard/users/u-ada')
    expect(mentionHref('ticket', T1)).toBe(`/dashboard/tickets/${T1}`)
    expect(mentionHref('machine', M1)).toBe(`/dashboard/machines/${M1}`)
    expect(mentionHref('part', T1)).toBe(`/dashboard/inventory/${T1}`)
    expect(mentionHref('client', T1)).toBe(`/dashboard/clients/${T1}`)
    expect(mentionHref('task', T1)).toBe(`/dashboard/tasks/${T1}`)
    expect(mentionHref('machine-group', T1)).toBe(`/dashboard/machine-groups/${T1}`)
    expect(mentionHref('personnel-group', T1)).toBe(`/dashboard/personnel-groups/${T1}`)
  })
})

describe('mention segments (what the views render as nodes)', () => {
  const resolved: TaskMention[] = [{ kind: 'machine', id: M1, label: 'L1 press (renamed)', url: null }]

  it('splits text, resolved mentions (current name, link) and unresolved tokens (no link)', () => {
    const segments = mentionSegments(`Bearing for @[Line 1 press](station:${M1.toUpperCase()}) and @[Bob](user:u-bob).`, resolved)
    expect(segments).toEqual([
      { type: 'text', text: 'Bearing for ' },
      { type: 'mention', kind: 'machine', id: M1, label: 'L1 press (renamed)', href: `/dashboard/machines/${M1}`, token: `@[Line 1 press](station:${M1.toUpperCase()})` },
      { type: 'text', text: ' and ' },
      { type: 'unresolved', label: 'Bob', kind: 'user', id: 'u-bob', token: '@[Bob](user:u-bob)' },
      { type: 'text', text: '.' }
    ])
  })

  it('an unknown kind is unresolved and keeps the kind as written', () => {
    expect(mentionSegments('@[Mars](planet:4)')).toEqual([{ type: 'unresolved', label: 'Mars', kind: 'planet', id: '4', token: '@[Mars](planet:4)' }])
  })

  it('tokens inside inline or fenced code stay literal code', () => {
    const text = `Use \`@[x](machine:${M1})\` or\n\`\`\`\n@[y](machine:${M1})\n\`\`\`\nthen @[z](machine:${M1})`
    const segments = mentionSegments(text, resolved)
    expect(segments.filter(s => s.type === 'code')).toEqual([
      { type: 'code', text: `@[x](machine:${M1})`, block: false },
      { type: 'code', text: `@[y](machine:${M1})\n`, block: true }
    ])
    expect(segments.filter(s => s.type === 'mention')).toHaveLength(1)
    // An unclosed backtick is ordinary text.
    expect(mentionSegments('a ` b')).toEqual([{ type: 'text', text: 'a ` b' }])
  })

  it('keeps markup-looking text as text (rendered as text nodes, never HTML)', () => {
    const evil = '<img src=x onerror=alert(1)> @[<b>x</b>](user:u-1)'
    const segments = mentionSegments(evil, [{ kind: 'user', id: 'u-1', label: '<script>', url: null }])
    expect(segments[0]).toEqual({ type: 'text', text: '<img src=x onerror=alert(1)> ' })
    expect(segments[1]).toMatchObject({ type: 'mention', label: '<script>', href: '/dashboard/users/u-1' })
  })

  it('summarizes unresolved mentions', () => {
    expect(unresolvedSummary([])).toBeNull()
    expect(unresolvedSummary([{ kind: 'user', id: 'u', label: 'Bob', token: '@[Bob](user:u)' }])).toContain('1 mention stays plain text')
  })
})

describe('the @ picker of an editor', () => {
  it('finds the mention being typed', () => {
    expect(activeMentionQuery('Ask @ad', 7)).toEqual({ start: 4, query: 'ad' })
    expect(activeMentionQuery('@', 1)).toEqual({ start: 0, query: '' })
    expect(activeMentionQuery('see (@Line 1', 12)).toEqual({ start: 5, query: 'Line 1' })
  })

  it('ignores e-mail addresses, finished tokens, line breaks and long runs', () => {
    expect(activeMentionQuery('ada@plant', 9)).toBeNull()
    expect(activeMentionQuery('@[Ada](user:u) ', 15)).toBeNull()
    expect(activeMentionQuery('@ad\nx', 5)).toBeNull()
    expect(activeMentionQuery('@ x', 3)).toBeNull()
    expect(activeMentionQuery(`@${'x'.repeat(41)}`, 42)).toBeNull()
  })

  it('replaces the typed query with the token and a space', () => {
    expect(insertMention('Ask @ad now', 4, 7, '@[Ada](user:u)')).toEqual({ text: 'Ask @[Ada](user:u) now', caret: 19 })
    expect(insertMention('Ask @ad', 4, 7, '@[Ada](user:u)')).toEqual({ text: 'Ask @[Ada](user:u) ', caret: 19 })
  })
})
