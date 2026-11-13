import { describe, it, expect, vi, beforeEach } from 'vitest'
import { existsSync } from 'node:fs'
import { resolve } from 'node:path'

// /api/skills/* passes the allowed SkillsController routes through as the caller; the BFF store is gone.
const { proxyToBackend, requirePolicy } = vi.hoisted(() => ({
  proxyToBackend: vi.fn(async (..._args: unknown[]) => 'proxied'),
  requirePolicy: vi.fn(async (..._args: unknown[]) => undefined)
}))
vi.mock('~~/server/utils/backendProxy', () => ({ proxyToBackend }))
vi.mock('~~/server/utils/authz', () => ({ requirePolicy }))

import handler from '~~/server/api/skills/[...path]'

const ID = '60606060-6060-4060-8060-606060606060'
const event = (method: string, path: string) => ({ method, context: { params: { path } }, node: { req: { method } } }) as any

beforeEach(() => { proxyToBackend.mockClear(); requirePolicy.mockClear() })

describe('skills BFF routes', () => {
  it.each([
    ['GET', 'catalog', false], ['POST', 'catalog', true], ['PUT', `catalog/${ID}`, true], ['DELETE', `catalog/${ID}`, true],
    ['GET', 'user', false], ['POST', 'user', true], ['DELETE', `user/${ID}`, true]
  ])('%s %s goes to the backend (write policy: %s)', async (method, path, write) => {
    await expect(handler(event(method, path))).resolves.toBe('proxied')
    expect(proxyToBackend).toHaveBeenCalledWith(expect.anything(), 'v1/skills', path, 'SkillsProxy')
    expect(requirePolicy).toHaveBeenCalledTimes(write ? 1 : 0)
    if (write) expect(requirePolicy).toHaveBeenCalledWith(expect.anything(), 'SkillsManagement')
  })

  it('404s anything else without calling the backend', async () => {
    for (const [method, path] of [['GET', 'qualified'], ['DELETE', 'catalog/skill-laser-4'], ['PUT', 'catalog'], ['GET', '../admin']]) {
      await expect(handler(event(method!, path!))).rejects.toMatchObject({ statusCode: 404 })
    }
    expect(proxyToBackend).not.toHaveBeenCalled()
  })

  it('has no BFF skills store any more', () => {
    expect(existsSync(resolve(__dirname, '../../../src/frontend/web/server/utils/skillsStore.ts'))).toBe(false)
  })
})
