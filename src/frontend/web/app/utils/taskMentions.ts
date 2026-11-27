import { buildEntityLink, controllerPath, groupPath, machinePath, taskPath } from './entityLinks'
import type { MentionKind, TaskMention, UnresolvedMention } from './taskTracking'
import type { ContextMenuContextData } from '~/types/contextMenu'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/**
 * Mentions in task descriptions and comments: the token grammar `@[label](kind:id)` (mirror of `TaskMentions` in
 * `src/shared/Heimdall.Shared/Data/TaskMentions.cs`), the kinds and their aliases, the link of a mention, and the split of
 * a text into segments the views render as nodes (never as HTML): plain text, inline / fenced code (tokens inside
 * code stay literal), resolved mentions (chips linking to the target) and unresolved tokens (muted text, no link).
 * Vue-free and unit-tested (tests/frontend/unit/TaskMentions.test.ts).
 */

export const MENTION_KINDS: readonly MentionKind[] = ['user', 'ticket', 'machine', 'part', 'task', 'client', 'machine-group', 'personnel-group']

/** What each kind is called in English (singular, plural); the UI shows {@link mentionKindLabel}. */
export const MENTION_KIND_LABELS: Record<MentionKind, { one: string; many: string }> = {
  user: { one: 'Person', many: 'People' },
  ticket: { one: 'Ticket', many: 'Tickets' },
  machine: { one: 'Station', many: 'Stations' },
  part: { one: 'Part', many: 'Parts' },
  task: { one: 'Task', many: 'Tasks' },
  client: { one: 'Controller', many: 'Controllers' },
  'machine-group': { one: 'Machine group', many: 'Machine groups' },
  'personnel-group': { one: 'Personnel group', many: 'Personnel groups' }
}

/** What a kind is called in the current language, singular or (`plural`) plural; an unknown kind as itself. */
export function mentionKindLabel(kind: MentionKind | string, plural = false): string {
  if (!(kind in MENTION_KIND_LABELS)) return kind
  return translate(currentAppLocale(), `tasks.mentions.${plural ? 'kinds' : 'kind'}.${kind}`)
}

const ALIASES: Record<string, MentionKind> = {
  user: 'user', person: 'user', people: 'user', users: 'user',
  ticket: 'ticket', tickets: 'ticket',
  machine: 'machine', machines: 'machine', station: 'machine', stations: 'machine',
  part: 'part', parts: 'part', inventory: 'part', item: 'part',
  task: 'task', tasks: 'task',
  client: 'client', clients: 'client', controller: 'client', controllers: 'client', 'client-pc': 'client',
  'machine-group': 'machine-group', machinegroup: 'machine-group', machine_group: 'machine-group', 'machine-groups': 'machine-group',
  'personnel-group': 'personnel-group', personnelgroup: 'personnel-group', personnel_group: 'personnel-group',
  'personnel-groups': 'personnel-group', team: 'personnel-group'
}

/** The canonical kind of a name or alias (case-insensitive; "station" is machine, "controller" client), or null. */
export function normalizeMentionKind(kind: string | null | undefined): MentionKind | null {
  if (typeof kind !== 'string') return null
  return Object.prototype.hasOwnProperty.call(ALIASES, kind.trim().toLowerCase()) ? ALIASES[kind.trim().toLowerCase()]! : null
}

export const MAX_MENTION_LABEL = 255
export const MAX_MENTION_ID = 128
/** The server reads at most this many tokens per text; the rest stay plain text. */
export const MAX_MENTIONS_PER_TEXT = 50

const TOKEN_SOURCE = String.raw`@\[([^\[\]\r\n]{1,255})\]\(([A-Za-z][A-Za-z_-]{0,31}):([^\s()\[\]]{1,128})\)`
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export interface MentionToken {
  /** Canonical kind; null when the token names an unknown kind. */
  kind: MentionKind | null
  rawKind: string
  id: string
  label: string
  /** The whole token text. */
  token: string
  /** Offset of the token in the text. */
  index: number
}

/** The mention tokens of `text` in order (at most {@link MAX_MENTIONS_PER_TEXT}), like the server reads them. */
export function parseMentions(text: string | null | undefined): MentionToken[] {
  if (!text || !text.includes('@[')) return []
  const result: MentionToken[] = []
  for (const match of text.matchAll(new RegExp(TOKEN_SOURCE, 'g'))) {
    if (result.length >= MAX_MENTIONS_PER_TEXT) break
    result.push({
      kind: normalizeMentionKind(match[2]), rawKind: match[2]!, id: match[3]!.trim(), label: match[1]!.trim(), token: match[0], index: match.index ?? 0
    })
  }
  return result
}

/**
 * The token for a target, `@[label](kind:id)`, or null when the kind is unknown or the id unusable. The label is cleaned
 * like the server cleans it: brackets and line breaks become spaces, at most 255 characters, empty: the id.
 */
export function mentionToken(kind: string, id: string, label: string | null | undefined): string | null {
  const canonical = normalizeMentionKind(kind)
  const target = id?.trim() ?? ''
  if (!canonical || !target || target.length > MAX_MENTION_ID || /[\s()[\]]/.test(target)) return null
  let clean = (label ?? '').replace(/[[\]\r\n]/g, ' ').trim()
  if (!clean) clean = target
  if (clean.length > MAX_MENTION_LABEL) clean = clean.slice(0, MAX_MENTION_LABEL).trimEnd()
  return `@[${clean}](${canonical}:${target})`
}

/** The stored form of a target id: GUID kinds as lower-case GUIDs (null when not a GUID), user ids trimmed. */
export function normalizeMentionId(kind: MentionKind, id: string | null | undefined): string | null {
  const trimmed = id?.trim() ?? ''
  if (!trimmed || trimmed.length > MAX_MENTION_ID) return null
  if (kind === 'user') return trimmed
  return GUID.test(trimmed) ? trimmed.toLowerCase() : null
}

/** A `kind:id` filter value (`GET /api/tasks?mentions=`) as canonical kind and stored id, or null. */
export function parseMentionFilter(value: string | null | undefined): { kind: MentionKind; id: string } | null {
  const text = value?.trim() ?? ''
  const colon = text.indexOf(':')
  if (colon <= 0) return null
  const kind = normalizeMentionKind(text.slice(0, colon))
  if (!kind) return null
  const id = normalizeMentionId(kind, text.slice(colon + 1))
  return id ? { kind, id } : null
}

export const mentionFilterValue = (kind: MentionKind, id: string) => `${kind}:${id}`

/** The board filtered to the tasks whose description or a comment mentions the target. */
export function tasksMentioningPath(kind: MentionKind, id: string): string {
  return `/dashboard/tasks?mentions=${encodeURIComponent(mentionFilterValue(kind, id))}`
}

/** The page of a mentioned object (entityLinks routes). */
export function mentionHref(kind: MentionKind, id: string): string {
  switch (kind) {
    case 'user': return buildEntityLink('user', id)
    case 'ticket': return buildEntityLink('ticket', id)
    case 'machine': return machinePath(id)
    case 'part': return buildEntityLink('inventory', id)
    case 'client': return controllerPath(id)
    case 'task': return taskPath(id)
    case 'machine-group':
    case 'personnel-group': return groupPath(kind, id)
  }
}

export type MentionSegment =
  | { type: 'text'; text: string }
  | { type: 'code'; text: string; block: boolean }
  | { type: 'mention'; kind: MentionKind; id: string; label: string; href: string; token: string }
  | { type: 'unresolved'; label: string; kind: string; id: string; token: string }

/** Fenced code (```...```) and inline code (`...`), in order; an unclosed backtick is plain text. */
const CODE = /```[\s\S]*?```|`[^`\n]+`/g

const key = (kind: string, id: string) => `${kind}:${id.toLowerCase()}`

/**
 * `text` as segments: code spans stay literal (a token inside code is code, not a mention); a token the server
 * resolved (`mentions`) becomes a mention with the target's current name and its link; any other token (unknown kind,
 * unknown / invisible target, beyond the server's limit) is `unresolved` and renders as muted text without a link.
 */
export function mentionSegments(text: string | null | undefined, mentions: readonly TaskMention[] = []): MentionSegment[] {
  if (!text) return []
  const resolved = new Map<string, TaskMention>()
  for (const m of mentions) {
    const kind = normalizeMentionKind(m.kind)
    if (kind) resolved.set(key(kind, m.id), m)
  }
  const segments: MentionSegment[] = []
  const pushText = (value: string) => {
    if (!value) return
    const last = segments[segments.length - 1]
    if (last?.type === 'text') last.text += value
    else segments.push({ type: 'text', text: value })
  }
  const prose = (part: string) => {
    let at = 0
    for (const t of parseMentionsUnbounded(part)) {
      pushText(part.slice(at, t.index))
      const id = t.kind ? normalizeMentionId(t.kind, t.id) : null
      const hit = t.kind && id ? resolved.get(key(t.kind, id)) : undefined
      if (t.kind && id && hit) {
        segments.push({ type: 'mention', kind: t.kind, id: hit.id, label: hit.label || t.label, href: mentionHref(t.kind, hit.id), token: t.token })
      } else {
        segments.push({ type: 'unresolved', label: t.label, kind: t.kind ?? t.rawKind, id: t.id, token: t.token })
      }
      at = t.index + t.token.length
    }
    pushText(part.slice(at))
  }
  let at = 0
  for (const match of text.matchAll(CODE)) {
    const index = match.index ?? 0
    prose(text.slice(at, index))
    const block = match[0].startsWith('```')
    segments.push({ type: 'code', text: block ? match[0].slice(3, -3).replace(/^\n/, '') : match[0].slice(1, -1), block })
    at = index + match[0].length
  }
  prose(text.slice(at))
  return segments
}

/** Every token of a text, without the server's per-text limit (rendering looks at all of them). */
function parseMentionsUnbounded(text: string): MentionToken[] {
  if (!text.includes('@[')) return []
  return [...text.matchAll(new RegExp(TOKEN_SOURCE, 'g'))].map(match => ({
    kind: normalizeMentionKind(match[2]), rawKind: match[2]!, id: match[3]!.trim(), label: match[1]!.trim(), token: match[0], index: match.index ?? 0
  }))
}

/**
 * A text with its mention tokens as plain `@label` text, for places whose server does not resolve mentions (ticket
 * notes): the token stays stored, the reader sees the name without a link.
 */
export function mentionsAsPlainText(text: string | null | undefined): string {
  if (!text || !text.includes('@[')) return text ?? ''
  return text.replace(new RegExp(TOKEN_SOURCE, 'g'), (_token, label: string) => `@${label.trim()}`)
}

/**
 * Unresolved mentions as the server lists them, for a "could not be linked" hint. A record without the list
 * (a comment pushed by an older backend, a partial test fixture) has none.
 */
export function unresolvedSummary(unresolved: readonly UnresolvedMention[] | null | undefined): string | null {
  if (!unresolved?.length) return null
  const names = unresolved.slice(0, 5).map(u => u.label).join(', ')
  return unresolved.length === 1
    ? translate(currentAppLocale(), 'tasks.mentions.unresolvedOne', { names })
    : translate(currentAppLocale(), 'tasks.mentions.unresolvedMany', { count: unresolved.length, names: `${names}${unresolved.length > 5 ? ', …' : ''}` })
}

// ---------------------------------------------------------------- the @ picker of an editor

/** Longest text after `@` the picker treats as a query (a longer run is ordinary text). */
export const MAX_MENTION_QUERY = 40

/**
 * The mention being typed at `caret`: the `@` that starts it (at the start of the text or after whitespace / an
 * opening bracket) and the text typed since (no line break, no `[`, at most {@link MAX_MENTION_QUERY} characters).
 * Null when the caret is not in one (an e-mail address `ada@plant.org`, an existing token `@[...]`).
 */
export function activeMentionQuery(text: string, caret: number): { start: number; query: string } | null {
  const end = Math.max(0, Math.min(caret, text.length))
  const from = Math.max(0, end - MAX_MENTION_QUERY - 1)
  const at = text.lastIndexOf('@', end - 1)
  if (at < from || at < 0) return null
  const before = at === 0 ? '' : text[at - 1]!
  if (before && !/[\s([{]/.test(before)) return null
  const query = text.slice(at + 1, end)
  if (/[\r\n[\]()]/.test(query) || query.startsWith(' ')) return null
  return { start: at, query }
}

/** `text` with the typed mention (`start` .. `caret`) replaced by `token` and a space; the caret goes after it. */
export function insertMention(text: string, start: number, caret: number, token: string): { text: string; caret: number } {
  const after = text.slice(caret)
  const spacer = after.startsWith(' ') ? '' : ' '
  const next = `${text.slice(0, start)}${token}${spacer}${after}`
  return { text: next, caret: start + token.length + 1 }
}

// ---------------------------------------------------------------- right-click menu of a mention chip

/**
 * The global right-click menu of a mention chip: the target as its entity kind (so the menu offers its usual
 * navigation) plus "Show tasks mentioning this", which `run` performs (the board's `mentions=` filter).
 */
export function mentionContext(kind: MentionKind, id: string, label: string, run: () => void): ContextMenuContextData {
  const commands = [{ id: 'tasks-mentioning', label: translate(currentAppLocale(), 'tasks.mentions.showTasks'), icon: 'open' as const, run }]
  const link = mentionHref(kind, id)
  switch (kind) {
    case 'machine': return { entityType: 'machine', entityId: id, entityName: label, machineId: id, machineName: label, link, commands }
    case 'client': return { entityType: 'controller', entityId: id, entityName: label, controllerId: id, link, commands }
    case 'ticket': return { entityType: 'ticket', entityId: id, entityName: label, link, commands }
    case 'part': return { entityType: 'inventory', entityId: id, entityName: label, link, commands }
    case 'user': return { entityType: 'user', entityId: id, entityName: label, link, commands }
    default: return { entityType: 'general', kindLabel: mentionKindLabel(kind), entityId: id, entityName: label, link, commands }
  }
}
