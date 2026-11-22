import { describe, expect, it } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

/**
 * Sample literals that only a dev build may contain. A production `nuxi build` replaces
 * `__HEIMDALL_DEV__` with `false` and drops a `__HEIMDALL_DEV__ ? [...] : []` literal; an ungated
 * literal ships in the release bundle even when a runtime flag keeps it from being served
 * (tools/check_frontend_release.py greps the build output for some of them).
 */
const WEB = resolve(__dirname, '../../../src/frontend/web')
const source = (relative: string) => readFileSync(resolve(WEB, relative), 'utf8')

function expectDevGated(relative: string, declaration: string) {
  const text = source(relative)
  const at = text.indexOf(declaration)
  expect(at, `${declaration} in ${relative}`).toBeGreaterThanOrEqual(0)
  const line = text.slice(at, text.indexOf('\n', at))
  expect(line, `${relative}: ${declaration} must be a __HEIMDALL_DEV__ ? [...] : [] literal`).toMatch(/=\s*__HEIMDALL_DEV__\s*\?/)
}

describe('sample literals are compiled into dev builds only', () => {
  it.each([
    ['server/api/inventory/tree.get.ts', 'const SEED_MACHINES'],
    ['server/api/inventory/tree.get.ts', 'const SEED_CLIENTS'],
    ['server/api/inventory/filter.ts', 'const SEED_INVENTORY'],
    ['server/utils/partsInventoryStore.ts', 'const DEV_SEED_TAGS'],
    ['server/utils/technicianRulesStore.ts', 'export const SEEDED_CANDIDATES'],
    ['server/utils/technicianRulesStore.ts', 'const INITIAL_TEAMS_OOO'],
    ['app/composables/useAuthSession.ts', 'export const DEMO_PERSONAS']
  ])('%s %s', (file, declaration) => {
    expectDevGated(file, declaration)
  })
})
