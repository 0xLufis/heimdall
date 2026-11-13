import { describe, it, expect } from 'vitest'
import { fuzzyMatch, matchFields, highlightPositions } from '~/utils/launcher/fuzzyMatch'
import { detectScopeKeyword, completeKeyword, parseLauncherQuery, scopeById, LAUNCHER_SCOPES } from '~/utils/launcher/launcherQuery'
import { rankResult, orderGroups, flattenGroups, EXACT_BOOST, FRECENCY_WEIGHT } from '~/utils/launcher/launcherRanking'
import { evaluateExpression, looksLikeArithmetic, convertUnits, formatNumber } from '~/utils/launcher/calculator'
import {
  recordFrecencyUse, frecencyBoosts, frecencyScore, recencyWeight, recentEntries, normalizeFrecencyEntries,
  mergeFrecencyEntries, forgetFrecencyEntry, MAX_FRECENCY_ENTRIES, MAX_FRECENCY_BYTES, type FrecencyEntry
} from '~/utils/launcher/frecency'
import type { LauncherResult } from '~/types/launcher'

const result = (over: Partial<LauncherResult> & { id: string; title: string }): LauncherResult => ({
  providerId: 'p',
  kind: 'station',
  icon: 'i-lucide-x',
  score: 0,
  searchFields: [over.title],
  actions: [],
  ...over
})

describe('fzf-style fuzzy matching', () => {
  it('matches subsequences case-insensitively and reports the matched positions', () => {
    const m = fuzzyMatch('op30', 'L01-OP030')
    expect(m).not.toBeNull()
    expect(m!.positions).toEqual([4, 5, 7, 8])
    expect(fuzzyMatch('xyz', 'L01-OP030')).toBeNull()
    expect(fuzzyMatch('', 'anything')).toEqual({ score: 1, positions: [] })
  })

  it('scores exact > prefix > word boundary > scattered', () => {
    const exact = fuzzyMatch('map', 'map')!.score
    const prefix = fuzzyMatch('map', 'mapping')!.score
    const boundary = fuzzyMatch('map', 'plant map')!.score
    const scattered = fuzzyMatch('map', 'my amplifier')!.score
    expect(exact).toBe(1)
    expect(prefix).toBeLessThan(1)
    expect(prefix).toBeGreaterThan(boundary)
    expect(boundary).toBeGreaterThan(scattered)
  })

  it('prefers camelCase and digit boundaries over mid-word hits', () => {
    expect(fuzzyMatch('tt', 'TicketTemplates')!.score).toBeGreaterThan(fuzzyMatch('tt', 'bottle')!.score)
    expect(fuzzyMatch('o3', 'OP030')!.score).toBeGreaterThan(0)
  })

  it('requires every token somewhere in the fields (AND) and weights earlier fields higher', () => {
    expect(matchFields('weld line2', ['Welding cell', 'Line2'])).not.toBeNull()
    expect(matchFields('weld line9', ['Welding cell', 'Line2'])).toBeNull()
    const inTitle = matchFields('cell', ['Welding cell', 'x'])!.score
    const inSecond = matchFields('cell', ['x', 'Welding cell'])!.score
    expect(inTitle).toBeGreaterThan(inSecond)
    expect(matchFields('weld', ['Welding cell'])!.titlePositions).toEqual([0, 1, 2, 3])
  })

  it('splits text into highlight segments from positions (text only, no HTML)', () => {
    expect(highlightPositions('<b>OP30', [3, 4])).toEqual([
      { text: '<b>', match: false },
      { text: 'OP', match: true },
      { text: '30', match: false }
    ])
    expect(highlightPositions('abc', [])).toEqual([{ text: 'abc', match: false }])
  })
})

describe('launcher keyword scoping', () => {
  it('turns a letter keyword followed by a space into a scope', () => {
    expect(detectScopeKeyword('t 42')).toEqual({ scope: 'tickets', rest: '42' })
    expect(detectScopeKeyword('s ')).toEqual({ scope: 'stations', rest: '' })
    expect(detectScopeKeyword('c ipc')).toEqual({ scope: 'controllers', rest: 'ipc' })
    expect(detectScopeKeyword('i bearing')).toEqual({ scope: 'inventory', rest: 'bearing' })
    expect(detectScopeKeyword('u anna')).toEqual({ scope: 'people', rest: 'anna' })
  })

  it('turns symbol keywords into a scope without a space', () => {
    expect(detectScopeKeyword('>theme')).toEqual({ scope: 'commands', rest: 'theme' })
    expect(detectScopeKeyword('=2+2')).toEqual({ scope: 'calculator', rest: '2+2' })
    expect(detectScopeKeyword('?')).toEqual({ scope: 'help', rest: '' })
  })

  it('leaves words that merely start with a keyword letter alone', () => {
    expect(detectScopeKeyword('tool')).toBeNull()
    expect(detectScopeKeyword('t')).toBeNull()
    expect(detectScopeKeyword('x foo')).toBeNull()
    expect(detectScopeKeyword('L01-OP030')).toBeNull()
  })

  it('completes a bare keyword on Tab', () => {
    expect(completeKeyword('t')).toBe('tickets')
    expect(completeKeyword(' s ')).toBe('stations')
    expect(completeKeyword('tk')).toBeNull()
  })

  it('parses a query and knows every scope', () => {
    expect(parseLauncherQuery('  op30 ', 'stations')).toEqual({ raw: '  op30 ', text: 'op30', scope: 'stations' })
    expect(scopeById('tickets')?.keyword).toBe('t')
    expect(new Set(LAUNCHER_SCOPES.map(s => s.keyword)).size).toBe(LAUNCHER_SCOPES.length)
  })
})

describe('launcher ranking', () => {
  const noFrecency = () => 0

  it('drops results the query does not match unless the provider vouches for them', () => {
    const r = result({ id: 'a', title: 'Plant map' })
    expect(rankResult(r, { weight: 1 }, { text: 'zzz', frecency: noFrecency })).toBeNull()
    const server = result({ id: 'b', title: 'Siemens S7', baseScore: 0.6 })
    expect(rankResult(server, { weight: 1 }, { text: 'siemsn', frecency: noFrecency })?.score).toBeCloseTo(0.6)
    // Stale results of the previous query must match the new text by themselves.
    expect(rankResult(server, { weight: 1 }, { text: 'siemsn', requireTextMatch: true, frecency: noFrecency })).toBeNull()
  })

  it('puts an exact id or handle on top', () => {
    const exact = rankResult(result({ id: 't', title: 'Gripper fault', searchFields: ['Gripper fault', 'TKT-000042'], exactKeys: ['TKT-000042', '42'] }), { weight: 1 }, { text: 'tkt-000042', frecency: noFrecency })!
    const other = rankResult(result({ id: 'u', title: 'TKT-000042 follow-up', searchFields: ['TKT-000042 follow-up'] }), { weight: 1 }, { text: 'tkt-000042', frecency: noFrecency })!
    expect(exact.score).toBeGreaterThan(EXACT_BOOST)
    expect(exact.score).toBeGreaterThan(other.score)
  })

  it('applies provider weights and the frecency boost', () => {
    const r = result({ id: 'a', title: 'Telemetry', frecencyKey: 'page:/t' })
    const plain = rankResult(r, { weight: 1 }, { text: 'tele', frecency: noFrecency })!.score
    const weighted = rankResult(r, { weight: 0.5 }, { text: 'tele', frecency: noFrecency })!.score
    const frequent = rankResult(r, { weight: 1 }, { text: 'tele', frecency: () => 1 })!.score
    expect(weighted).toBeCloseTo(plain / 2)
    expect(frequent - plain).toBeCloseTo(FRECENCY_WEIGHT)
  })

  it('orders groups by their best hit, cuts them and removes duplicates', () => {
    const groups = orderGroups([
      { providerId: 'a', label: 'A', order: 1, results: [result({ id: 'a1', title: 'x', score: 0.3, frecencyKey: 'k' })] },
      { providerId: 'b', label: 'B', order: 2, results: [result({ id: 'b1', title: 'y', score: 0.9, frecencyKey: 'k' }), result({ id: 'b2', title: 'z', score: 0.5 }), result({ id: 'b3', title: 'w', score: 0.1 })] }
    ], 2)
    expect(groups.map(g => g.providerId)).toEqual(['b'])
    expect(flattenGroups(groups).map(r => r.id)).toEqual(['b1', 'b2'])
  })
})

describe('launcher calculator', () => {
  it('evaluates arithmetic without eval', () => {
    expect(evaluateExpression('2*(3+4)')).toBe(14)
    expect(evaluateExpression('2^3^2')).toBe(512)
    expect(evaluateExpression('-3 + 10 % 4')).toBe(-1)
    expect(evaluateExpression('sqrt(16) + pi - pi')).toBe(4)
    expect(evaluateExpression('1/0')).toBeNull()
    expect(evaluateExpression('2 +')).toBeNull()
    expect(evaluateExpression('alert(1)')).toBeNull()
    expect(evaluateExpression('constructor')).toBeNull()
  })

  it('only claims global queries that are clearly arithmetic', () => {
    expect(looksLikeArithmetic('12*4')).toBe(true)
    expect(looksLikeArithmetic('(3+4)/2')).toBe(true)
    expect(looksLikeArithmetic('L01-OP030')).toBe(false)
    expect(looksLikeArithmetic('TKT-000042')).toBe(false)
    expect(looksLikeArithmetic('2026-11-13')).toBe(false)
    expect(looksLikeArithmetic('42')).toBe(false)
  })

  it('converts shop-floor units', () => {
    expect(convertUnits('10 bar to psi')!.result).toBeCloseTo(145.038, 2)
    expect(convertUnits('100 c in f')).toMatchObject({ result: 212, toLabel: '°F' })
    expect(convertUnits('5,5 kW -> hp')!.result).toBeCloseTo(7.3756, 3)
    expect(convertUnits('3 m3/h to l/min')!.result).toBeCloseTo(50)
    expect(convertUnits('10 bar to kg')).toBeNull()
    expect(convertUnits('bar to psi')).toBeNull()
  })

  it('formats results without float noise', () => {
    expect(formatNumber(0.1 + 0.2)).toBe('0.3')
    expect(formatNumber(1 / 3)).toBe('0.3333333333')
    expect(formatNumber(2e20)).toBe('2.000000e+20')
  })
})

describe('launcher frecency', () => {
  const DAY = 86_400_000
  const now = 1_800_000_000_000
  const use = (key: string, title = key) => ({ key, kind: key.split(':')[0]!, title, route: `/x/${key}` })

  it('rises with use count and decays with age', () => {
    expect(recencyWeight(DAY)).toBeGreaterThan(recencyWeight(20 * DAY))
    expect(frecencyScore({ count: 5, lastUsed: now }, now)).toBeGreaterThan(frecencyScore({ count: 1, lastUsed: now }, now))
    expect(frecencyScore({ count: 5, lastUsed: now - 100 * DAY }, now)).toBeLessThan(frecencyScore({ count: 2, lastUsed: now }, now))
  })

  it('records uses, normalises boosts to [0, 1] and lists recents newest first', () => {
    let list: FrecencyEntry[] = []
    list = recordFrecencyUse(list, use('ticket:1'), now - 2 * DAY)
    list = recordFrecencyUse(list, use('ticket:1'), now - DAY)
    list = recordFrecencyUse(list, use('page:/map'), now)
    expect(list.find(e => e.key === 'ticket:1')!.count).toBe(2)
    const boosts = frecencyBoosts(list, now)
    expect(boosts.get('ticket:1')).toBe(1)
    expect(boosts.get('page:/map')!).toBeLessThan(1)
    expect(recentEntries(list).map(e => e.key)).toEqual(['page:/map', 'ticket:1'])
    expect(recentEntries(list, 'ticket').map(e => e.key)).toEqual(['ticket:1'])
    expect(forgetFrecencyEntry(list, 'ticket:1').map(e => e.key)).toEqual(['page:/map'])
  })

  it('keeps the list bounded', () => {
    let list: FrecencyEntry[] = []
    for (let i = 0; i < MAX_FRECENCY_ENTRIES + 20; i++) list = recordFrecencyUse(list, use(`ticket:${i}`, 'x'.repeat(300)), now + i)
    expect(list.length).toBe(MAX_FRECENCY_ENTRIES)
    expect(JSON.stringify(normalizeFrecencyEntries(list, now)).length).toBeLessThanOrEqual(MAX_FRECENCY_BYTES)
  })

  it('rejects unsafe or malformed stored entries', () => {
    const list = normalizeFrecencyEntries([
      { key: 'ticket:1', title: 'ok', route: '/dashboard/tickets/1', count: 2, lastUsed: now },
      { key: 'ticket:2', title: 'external', route: 'https://evil.example', count: 1, lastUsed: now },
      { key: 'ticket:3', title: 'protocol relative', route: '//evil.example', count: 1, lastUsed: now },
      { key: 'bad key', title: 'x', count: 1, lastUsed: now },
      { key: 'page:/x', title: '', count: 1, lastUsed: now },
      { key: 'page:/y', title: 'icon', icon: 'javascript:alert(1)', count: 1, lastUsed: now },
      'garbage'
    ], now)
    expect(list.map(e => e.key)).toEqual(['ticket:1', 'ticket:2', 'ticket:3', 'page:/y'])
    expect(list.find(e => e.key === 'ticket:2')!.route).toBeUndefined()
    expect(list.find(e => e.key === 'ticket:3')!.route).toBeUndefined()
    expect(list.find(e => e.key === 'page:/y')!.icon).toBeUndefined()
    expect(normalizeFrecencyEntries({ not: 'a list' })).toEqual([])
  })

  it('merges the server and the local copy', () => {
    const a = [{ key: 'ticket:1', kind: 'ticket', title: 'old', count: 5, lastUsed: now - DAY }]
    const b = [{ key: 'ticket:1', kind: 'ticket', title: 'new', count: 2, lastUsed: now }, { key: 'page:/m', kind: 'page', title: 'm', count: 1, lastUsed: now }]
    const merged = mergeFrecencyEntries(a, b, now)
    expect(merged.find(e => e.key === 'ticket:1')).toMatchObject({ title: 'new', count: 5, lastUsed: now })
    expect(merged).toHaveLength(2)
  })
})
