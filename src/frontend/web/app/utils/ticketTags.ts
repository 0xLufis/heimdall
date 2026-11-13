/** Prefix every ticket tag carries. */
export const TICKET_TAG_PREFIX = '#'

/**
 * Normalises user-typed ticket tag text to its stored form (`foo` and `#foo` both become `#foo`).
 * Returns `null` for blank input.
 */
export function normalizeTicketTag(raw: string): string | null {
  const trimmed = raw.trim()
  if (!trimmed) return null
  return trimmed.startsWith(TICKET_TAG_PREFIX) ? trimmed : `${TICKET_TAG_PREFIX}${trimmed}`
}
