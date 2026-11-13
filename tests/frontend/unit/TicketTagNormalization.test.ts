import { describe, it, expect } from 'vitest'
import { normalizeTicketTag } from '~/utils/ticketTags'

describe('normalizeTicketTag', () => {
  it('adds the # prefix and trims whitespace', () => {
    expect(normalizeTicketTag('  servo-drift ')).toBe('#servo-drift')
  })

  it('keeps an existing # prefix, so typed and prefixed forms dedupe to one tag', () => {
    expect(normalizeTicketTag('#servo-drift')).toBe(normalizeTicketTag('servo-drift'))
  })

  it('rejects blank input', () => {
    expect(normalizeTicketTag('   ')).toBeNull()
  })
})
