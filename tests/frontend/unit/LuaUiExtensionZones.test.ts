import { describe, it, expect } from 'vitest'
import { readFileSync, readdirSync, statSync } from 'node:fs'
import { join } from 'node:path'

/**
 * Every UI extension zone the backend accepts (`LuaUiTargetZone`, `UiLuaApi.ParseZone`) is rendered by a page: a
 * `DynamicUiExtensions` with that zone is mounted somewhere in the web app, so a registered extension is never a dead
 * option (defect 3 of the Lua reference: only the station zone was shown).
 */
const ROOT = join(__dirname, '../../..')
const APP = join(ROOT, 'src/frontend/web/app')

function vueFiles(dir: string): string[] {
  return readdirSync(dir).flatMap(name => {
    const path = join(dir, name)
    if (statSync(path).isDirectory()) return vueFiles(path)
    return name.endsWith('.vue') ? [path] : []
  })
}

describe('Lua UI extension zones', () => {
  const backendZones = [...readFileSync(join(ROOT, 'src/shared/lua/Models/LuaUiModels.cs'), 'utf8')
    .split('enum LuaUiTargetZone')[1]!.split('}')[0]!.matchAll(/([A-Za-z]+) = \d+/g)].map(m => m[1]!).sort()
  const frontendZones = [...readFileSync(join(APP, 'types/lua.ts'), 'utf8')
    .split('export type LuaUiTargetZone =')[1]!.split('\n\n')[0]!.matchAll(/'([A-Za-z]+)'/g)].map(m => m[1]!).sort()
  const mounted = new Set(vueFiles(APP).flatMap(file =>
    [...readFileSync(file, 'utf8').matchAll(/<DynamicUiExtensions[^>]*\bzone="([A-Za-z]+)"/g)].map(m => m[1]!)))

  it('the web app knows the same zones as the backend', () => {
    expect(backendZones.length).toBeGreaterThanOrEqual(5)
    expect(frontendZones).toEqual(backendZones)
  })

  it('mounts DynamicUiExtensions for every zone', () => {
    for (const zone of backendZones) expect(mounted, zone).toContain(zone)
  })
})
