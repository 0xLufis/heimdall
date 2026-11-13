/**
 * fzf-style fuzzy matching for the launcher (Vue-free, unit-tested).
 *
 * A pattern matches a text when its characters appear in the text in order (case-insensitive
 * subsequence). Of the possible alignments the shortest window ending at the first full match is
 * taken (fzf's v1 algorithm), and it is scored like fzf does: every matched character earns
 * points, characters at a word boundary (after a space, `-`, `_`, `/`, `.` or at a camelCase /
 * letter-digit transition) earn a bonus, the first pattern character's bonus counts double,
 * consecutive characters inherit the bonus of the chunk they continue, and gaps cost points.
 * The raw score is normalised to (0, 1] against the best score the pattern could get.
 */

const SCORE_MATCH = 16
const SCORE_GAP_START = -3
const SCORE_GAP_EXTENSION = -1
const BONUS_BOUNDARY = 8
const BONUS_CAMEL = 7
const BONUS_CONSECUTIVE = 4
const BONUS_FIRST_CHAR_MULTIPLIER = 2
/** Share of the normalised score the alignment earns; the rest rewards matching at the text start. */
const ALIGNMENT_SHARE = 0.95
const TEXT_START_BONUS = 0.03
/** Per extra character of the text beyond the pattern, up to {@link LENGTH_PENALTY_SPAN}. */
const LENGTH_PENALTY = 0.04
const LENGTH_PENALTY_SPAN = 60
/** Relative weight lost per field position (title 1.0, next 0.96 ...), floored. */
const FIELD_DECAY = 0.04
const FIELD_WEIGHT_FLOOR = 0.8

export interface FuzzyMatch {
  /** Normalised relevance in (0, 1]; 1 only for an exact (case-insensitive) match. */
  score: number
  /** Indexes of the matched characters in the text. */
  positions: number[]
}

type CharClass = 'lower' | 'upper' | 'digit' | 'other'

function charClass(ch: string | undefined): CharClass {
  if (ch === undefined) return 'other'
  if (ch >= 'a' && ch <= 'z') return 'lower'
  if (ch >= 'A' && ch <= 'Z') return 'upper'
  if (ch >= '0' && ch <= '9') return 'digit'
  // Letters outside ASCII (umlauts ...) count as lower-case letters.
  return ch.toLowerCase() !== ch.toUpperCase() ? (ch === ch.toLowerCase() ? 'lower' : 'upper') : 'other'
}

/** Bonus of a match at `index`, from the class of the character before it. */
function positionBonus(text: string, index: number): number {
  if (index === 0) return BONUS_BOUNDARY
  const prev = charClass(text[index - 1])
  const cur = charClass(text[index])
  if (prev === 'other' && cur !== 'other') return BONUS_BOUNDARY
  if (prev === 'lower' && cur === 'upper') return BONUS_CAMEL
  if (prev !== 'digit' && prev !== 'other' && cur === 'digit') return BONUS_CAMEL
  if (prev === 'digit' && (cur === 'lower' || cur === 'upper')) return BONUS_CAMEL
  return 0
}

/** Best raw score a pattern of `length` characters can reach (a prefix match at a boundary). */
function maxRawScore(length: number): number {
  if (length <= 0) return 1
  return SCORE_MATCH + BONUS_BOUNDARY * BONUS_FIRST_CHAR_MULTIPLIER + (length - 1) * (SCORE_MATCH + BONUS_BOUNDARY)
}

/**
 * Matches `pattern` against `text`. Returns null when the pattern is not a subsequence of the text.
 * An empty pattern matches everything with score 1 and no positions.
 */
export function fuzzyMatch(pattern: string, text: string): FuzzyMatch | null {
  const p = pattern.toLowerCase()
  const source = String(text ?? '')
  const t = source.toLowerCase()
  if (p.length === 0) return { score: 1, positions: [] }
  if (t.length < p.length) return null

  // Forward scan: the first index where the whole pattern has been seen.
  let pi = 0
  let end = -1
  for (let ti = 0; ti < t.length; ti++) {
    if (t[ti] === p[pi]) {
      pi++
      if (pi === p.length) {
        end = ti
        break
      }
    }
  }
  if (end < 0) return null

  // Backward scan from there: the shortest window that still holds the pattern.
  pi = p.length - 1
  let start = end
  for (let ti = end; ti >= 0; ti--) {
    if (t[ti] === p[pi]) {
      pi--
      if (pi < 0) {
        start = ti
        break
      }
    }
  }

  // Score the window, picking matches greedily from its start (fzf v1).
  const positions: number[] = []
  let raw = 0
  let inGap = false
  let consecutive = 0
  let chunkBonus = 0
  pi = 0
  for (let ti = start; ti <= end && pi < p.length; ti++) {
    if (t[ti] === p[pi]) {
      let bonus = positionBonus(source, ti)
      if (consecutive === 0) {
        chunkBonus = bonus
      } else {
        // A character continuing a chunk is worth at least the chunk's start bonus.
        if (bonus === BONUS_BOUNDARY) chunkBonus = bonus
        bonus = Math.max(bonus, chunkBonus, BONUS_CONSECUTIVE)
      }
      raw += SCORE_MATCH + (pi === 0 ? bonus * BONUS_FIRST_CHAR_MULTIPLIER : bonus)
      positions.push(ti)
      consecutive++
      inGap = false
      pi++
    } else {
      raw += inGap ? SCORE_GAP_EXTENSION : SCORE_GAP_START
      inGap = true
      consecutive = 0
      chunkBonus = 0
    }
  }

  if (t === p) return { score: 1, positions }
  const extra = Math.min(t.length - p.length, LENGTH_PENALTY_SPAN) / LENGTH_PENALTY_SPAN
  // At most 0.98: only the exact match scores 1.
  const normalised = (raw / maxRawScore(p.length)) * ALIGNMENT_SHARE + (positions[0] === 0 ? TEXT_START_BONUS : 0) - extra * LENGTH_PENALTY
  return { score: Math.max(0.01, Math.min(ALIGNMENT_SHARE + TEXT_START_BONUS, normalised)), positions }
}

export function tokenize(query: string): string[] {
  return (query || '').toLowerCase().split(/\s+/).filter(Boolean)
}

export interface FieldsMatch {
  /** Mean of the tokens' best (field-weighted) scores, in (0, 1]. */
  score: number
  /** Matched character positions within the first field (the title), for highlighting. */
  titlePositions: number[]
}

/**
 * Matches a whitespace-tokenised query against the fields of a record (most important first).
 * Every token has to match some field (AND, so "weld line2" narrows); each takes its best field
 * score, weighted by the field's position. Null when a token matches nowhere.
 */
export function matchFields(query: string, fields: ReadonlyArray<string | null | undefined>): FieldsMatch | null {
  const tokens = tokenize(query)
  if (tokens.length === 0) return { score: 1, titlePositions: [] }
  const titlePositions = new Set<number>()
  let total = 0
  for (const token of tokens) {
    let best = 0
    for (let i = 0; i < fields.length; i++) {
      const field = fields[i]
      if (!field) continue
      const match = fuzzyMatch(token, field)
      if (!match) continue
      const weighted = match.score * Math.max(FIELD_WEIGHT_FLOOR, 1 - i * FIELD_DECAY)
      if (weighted > best) best = weighted
      if (i === 0) for (const pos of match.positions) titlePositions.add(pos)
    }
    if (best === 0) return null
    total += best
  }
  return { score: total / tokens.length, titlePositions: [...titlePositions].sort((a, b) => a - b) }
}

export interface HighlightSegment {
  text: string
  match: boolean
}

/**
 * Splits `text` into matched / unmatched runs for the given positions. Rendering the segments as
 * text nodes keeps entity names inert (backend data is never interpreted as HTML).
 */
export function highlightPositions(text: string, positions: ReadonlyArray<number> | undefined): HighlightSegment[] {
  const source = String(text ?? '')
  if (!source) return []
  if (!positions || positions.length === 0) return [{ text: source, match: false }]
  const marked = new Set(positions)
  const segments: HighlightSegment[] = []
  let current = ''
  let currentMatch = marked.has(0)
  for (let i = 0; i < source.length; i++) {
    const isMatch = marked.has(i)
    if (isMatch !== currentMatch && current) {
      segments.push({ text: current, match: currentMatch })
      current = ''
    }
    currentMatch = isMatch
    current += source[i]
  }
  if (current) segments.push({ text: current, match: currentMatch })
  return segments
}
