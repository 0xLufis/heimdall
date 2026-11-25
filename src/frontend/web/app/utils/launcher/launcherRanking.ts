import type { LauncherGroup, LauncherProvider, LauncherResult } from '~/types/launcher'
import { matchFields } from './fuzzyMatch'

/**
 * Ranking of launcher results (Vue-free, unit-tested).
 *
 *   score = match x provider weight + exact-id boost + frecency x FRECENCY_WEIGHT
 *
 * - match: the fzf-style score of the query against the result's search fields; a result a
 *   provider already matched (server hits, calculations) keeps its own `baseScore` when the fuzzy
 *   match is weaker or fails (typo matches of the server are no subsequences).
 * - exact-id boost: the query equals one of the result's identifiers (ticket number, hostname,
 *   CAD handle, station id ...), so `TKT-000042` or `L01-OP030` always comes first.
 * - frecency: how often and how lately the user picked the result (0 - 1).
 *
 * Groups are ordered by their best result, so the best hit is the first row.
 */

export const EXACT_BOOST = 1
export const PREFIX_ID_BOOST = 0.25
export const FRECENCY_WEIGHT = 0.35
/** Rows per group in a global query, and in a scoped one. */
export const GLOBAL_GROUP_LIMIT = 5
export const SCOPED_GROUP_LIMIT = 50
/** Score of a result in the empty launcher (before frecency). */
const EMPTY_QUERY_SCORE = 0.5

const normaliseId = (value: string) => value.trim().toLowerCase()

export interface RankInput {
  /** Search text of the query (empty for the empty launcher). */
  text: string
  /** Re-ranking stale results of the previous query: the provider's own score no longer counts. */
  requireTextMatch?: boolean
  frecency: (key: string) => number
}

/** The ranked copy of a result, or null when it does not match the query. */
export function rankResult(result: LauncherResult, provider: Pick<LauncherProvider, 'weight'>, input: RankInput): LauncherResult | null {
  const text = input.text.trim()
  const boost = result.frecencyKey ? input.frecency(result.frecencyKey) * FRECENCY_WEIGHT : 0
  if (!text) {
    return { ...result, score: (result.baseScore ?? EMPTY_QUERY_SCORE) * provider.weight + boost, matches: undefined }
  }

  const fields = result.searchFields.length > 0 ? result.searchFields : [result.title]
  const fuzzy = matchFields(text, fields)
  let match = fuzzy?.score ?? 0
  if (!input.requireTextMatch && result.baseScore !== undefined) match = Math.max(match, result.baseScore)
  if (match <= 0) return null

  const query = normaliseId(text)
  let exact = 0
  for (const key of result.exactKeys ?? []) {
    const id = normaliseId(key)
    if (!id) continue
    if (id === query) {
      exact = EXACT_BOOST
      break
    }
    if (query.length >= 3 && id.startsWith(query)) exact = Math.max(exact, PREFIX_ID_BOOST)
  }

  return { ...result, score: match * provider.weight + exact + boost, matches: fuzzy?.titlePositions }
}

/** Results in descending score; equal scores keep the provider's order. */
export function sortByScore(results: LauncherResult[]): LauncherResult[] {
  return results
    .map((r, i) => ({ r, i }))
    .sort((a, b) => b.r.score - a.r.score || a.i - b.i)
    .map(x => x.r)
}

/** Drops later results whose frecency key (or id) an earlier, better one already has. */
export function dedupeResults(groups: LauncherGroup[]): LauncherGroup[] {
  const seen = new Set<string>()
  return groups.map(group => ({
    ...group,
    results: group.results.filter((result) => {
      const key = result.frecencyKey ?? result.id
      if (seen.has(key)) return false
      seen.add(key)
      return true
    })
  })).filter(group => group.results.length > 0)
}

/** Groups ordered by their best result (ties: provider order), each cut to `limit` rows. */
export function orderGroups(groups: Array<LauncherGroup & { order: number }>, limit: number): LauncherGroup[] {
  const sorted = groups
    .map(g => ({ ...g, results: sortByScore(g.results) }))
    .filter(g => g.results.length > 0)
    .sort((a, b) => (b.results[0]!.score - a.results[0]!.score) || a.order - b.order)
  return dedupeResults(sorted.map(({ order: _order, ...g }) => ({ ...g, results: g.results.slice(0, limit) })))
}

/** Rows in display (and keyboard) order. */
export function flattenGroups(groups: readonly LauncherGroup[]): LauncherResult[] {
  const flat: LauncherResult[] = []
  for (const group of groups) flat.push(...group.results)
  return flat
}
