import { describe, expect, it } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

/**
 * Security review r10 D-8: the CSP had no `frame-ancestors`, `base-uri`, `object-src` or `form-action`. Read from
 * nuxt.config.ts as text (the route rule that sends the headers on every response).
 */
const config = readFileSync(resolve(__dirname, '../../../src/frontend/web/nuxt.config.ts'), 'utf8')
const csp = /'Content-Security-Policy': '((?:\\'|[^'])*)'/.exec(config)?.[1]?.replace(/\\'/g, '\'') ?? ''
const directives = new Map(csp.split(';').map(d => d.trim()).filter(Boolean).map((d) => {
  const [name, ...values] = d.split(/\s+/)
  return [name!, values.join(' ')] as const
}))

describe('Content-Security-Policy and framing headers (r10 D-8)', () => {
  it('forbids framing by other origins, plugins, foreign base URLs and form targets', () => {
    expect(directives.get('frame-ancestors')).toBe('\'self\'')
    expect(directives.get('object-src')).toBe('\'none\'')
    expect(directives.get('base-uri')).toBe('\'self\'')
    expect(directives.get('form-action')).toBe('\'self\'')
  })

  it('keeps X-Frame-Options for browsers without frame-ancestors', () => {
    expect(config).toContain('\'X-Frame-Options\': \'SAMEORIGIN\'')
  })

  it('keeps the directives the app needs (scripts, workers, styles, fonts, images, connections)', () => {
    expect(directives.get('default-src')).toBe('\'self\'')
    expect(directives.get('worker-src')).toBe('\'self\' blob:')
    expect(directives.get('script-src')).toContain('\'self\'')
    expect(directives.get('connect-src')).toContain('\'self\'')
  })
})
