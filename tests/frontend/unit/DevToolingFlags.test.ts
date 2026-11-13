import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { isNuxtDevtoolsEnabled } from '~/utils/devToolingFlags'

describe('Nuxt DevTools opt-in', () => {
  it('is off unless explicitly enabled in development', () => {
    expect(isNuxtDevtoolsEnabled({ NODE_ENV: 'development' })).toBe(false)
    expect(isNuxtDevtoolsEnabled({ NODE_ENV: 'development', HEIMDALL_NUXT_DEVTOOLS: 'false' })).toBe(false)
    expect(isNuxtDevtoolsEnabled({ NODE_ENV: 'development', HEIMDALL_NUXT_DEVTOOLS: 'true' })).toBe(true)
    expect(isNuxtDevtoolsEnabled({ NODE_ENV: 'production', HEIMDALL_NUXT_DEVTOOLS: 'true' })).toBe(false)
  })

  it('nuxt.config uses the flag', () => {
    const config = fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web/nuxt.config.ts'), 'utf-8')
    expect(config).toContain('devtools: { enabled: isNuxtDevtoolsEnabled(process.env) }')
  })
})
