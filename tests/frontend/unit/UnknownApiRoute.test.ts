import { describe, it, expect } from 'vitest'
import { existsSync, readdirSync } from 'node:fs'
import { resolve } from 'node:path'
import handler from '~~/server/api/[...unknown]'

/** An unknown `/api/**` path is a 404 API error, never the SPA shell with 200. */
describe('unknown API route', () => {
  it('answers 404 with the method and path, without the query string', () => {
    const event = { method: 'POST', path: '/api/tasks/123/move?x=1', context: {}, node: { req: {}, res: {} } } as never
    try {
      handler(event)
      expect.unreachable('the catch-all must throw')
    } catch (err) {
      expect(err).toMatchObject({ statusCode: 404, message: 'No API route for POST /api/tasks/123/move' })
    }
  })

  it('is the only catch-all directly under server/api, so every real route is more specific', () => {
    const dir = resolve(__dirname, '../../../src/frontend/web/server/api')
    expect(existsSync(dir)).toBe(true)
    expect(readdirSync(dir).filter(f => f.startsWith('[...'))).toEqual(['[...unknown].ts'])
  })
})
