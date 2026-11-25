import { describe, it, expect } from 'vitest'
import { readFileSync, readdirSync } from 'node:fs'
import { join } from 'node:path'
import { LUA_API_REFERENCE } from '../../../src/frontend/web/app/utils/lua/luaApiReference'
import { BROWSER_API } from '../../../src/frontend/web/app/utils/lua/browser/lint'

/**
 * Keeps the Lua reference (docs/api/LUA_REFERENCE.md, docs/api/LUA_AGENT_API.md) and the in-app reference honest against
 * the code: every function the runtimes register is documented and indexed, the index names nothing that does not
 * exist, and the in-app `mutates` flags are exactly the writes a dry run records.
 */

const ROOT = join(__dirname, '../../..')
const read = (path: string) => readFileSync(join(ROOT, path), 'utf8')

/** `global.name` of every `table["name"] = (Func|Action)<` in the backend's API files (as the in-app reference test does). */
function serverFunctions(): string[] {
  const dir = 'src/shared/lua/Apis'
  const names: string[] = []
  for (const file of readdirSync(join(ROOT, dir)).filter(f => f.endsWith('.cs'))) {
    const source = read(`${dir}/${file}`)
    const global = source.match(/Globals\["([a-z_]+)"\]/)?.[1]
    if (!global) continue
    for (const m of source.matchAll(/table\["([a-z_]+)"\] = \((?:Func|Action)</g)) names.push(`${global}.${m[1]}`)
  }
  return names.sort()
}

/** `global.name` of every `x["name"] = DynValue.NewCallback(...)` / `LogFunction(...)` in the agent's Lua API files. */
function agentFunctions(): string[] {
  const dir = 'src/agent/Heimdall.Agent.Daemon/Infrastructure/Plugins/Lua/Apis'
  const names: string[] = []
  for (const file of readdirSync(join(ROOT, dir)).filter(f => f.endsWith('.cs'))) {
    const source = read(`${dir}/${file}`)
    for (const m of source.matchAll(/\b([a-z]+)\["([a-z_]+)"\] = (?:DynValue\.NewCallback|LogFunction)\(/g)) {
      // Only tables the file publishes as globals (rows of result tables are not functions).
      if (source.includes(`Globals["${m[1]}"]`)) names.push(`${m[1]}.${m[2]}`)
    }
  }
  return [...new Set(names)].sort()
}

const BROWSER_FUNCTIONS = Object.entries(BROWSER_API).flatMap(([g, fns]) => fns.map(f => `${g}.${f}`)).sort()

/** The rows of the reference's function index: the functions each names and the runtimes (S, B, A). */
function indexRows(): Array<{ functions: string[]; runtimes: string[] }> {
  const doc = read('docs/api/LUA_REFERENCE.md')
  const section = doc.slice(doc.indexOf('## 9. Function index'), doc.indexOf('## 10. '))
  return section.split('\n')
    .filter(line => line.startsWith('| `'))
    .map(line => {
      const [, first, runtime] = line.split('|')
      const functions = [...first!.matchAll(/`([a-z_]+\.[a-z_]+)\(/g)].map(m => m[1]!)
      return { functions, runtimes: runtime!.split(',').map(r => r.trim()) }
    })
}

function indexed(runtime: string): string[] {
  return [...new Set(indexRows().filter(r => r.runtimes.includes(runtime)).flatMap(r => r.functions))].sort()
}

describe('Lua reference documentation', () => {
  it('extracts the functions the runtimes register', () => {
    // Guards the extraction itself: a refactor that changes the registration style must not make the checks vacuous.
    expect(serverFunctions().length).toBeGreaterThanOrEqual(50)
    expect(agentFunctions().length).toBeGreaterThanOrEqual(35)
    expect(BROWSER_FUNCTIONS).toEqual(['fmt.datetime', 'fmt.duration', 'fmt.number', 'fmt.percent', 'fmt.relative', 'ui.badge', 'ui.toast'])
  })

  it('indexes exactly the server functions the backend registers', () => {
    expect(indexed('S')).toEqual(serverFunctions())
  })

  it('indexes exactly the agent functions the agent registers', () => {
    expect(indexed('A')).toEqual(agentFunctions())
  })

  it('indexes exactly the browser functions of the client sandbox', () => {
    expect(indexed('B')).toEqual(BROWSER_FUNCTIONS)
  })

  it('documents every server function in a table of section 4 and every agent function in LUA_AGENT_API.md', () => {
    const reference = read('docs/api/LUA_REFERENCE.md')
    const server = reference.slice(reference.indexOf('## 4. Server scripts'), reference.indexOf('## 5. '))
    for (const fn of serverFunctions()) expect(server, fn).toContain(`| \`${fn}(`)
    const agent = read('docs/api/LUA_AGENT_API.md')
    for (const fn of agentFunctions()) expect(agent, fn).toContain(`\`${fn}(`)
    const browser = reference.slice(reference.indexOf('## 5. Browser client scripts'), reference.indexOf('## 6. '))
    for (const fn of BROWSER_FUNCTIONS) expect(browser, fn).toContain(`| \`${fn}(`)
  })
})

describe('In-app Lua reference: mutating calls', () => {
  // Lua functions whose write a dry run records under another operation's name.
  const RECORDED_AS: Record<string, string> = {
    'tasks.assign': 'tasks.update',
    'tickets.trigger_preventive_maintenance': 'tickets.create',
    'tickets.create_from_analytics': 'tickets.create'
  }

  it('flags exactly the functions whose writes a dry run records', () => {
    const source = read('src/shared/lua/Bridge/DryRunLuaPlantDataProvider.cs')
    const recorded = new Set([...source.matchAll(/(?:Record|RecordChangeAsync)\("([a-z_]+\.[a-z_]+)"/g)].map(m => m[1]!))
    expect(recorded.size).toBeGreaterThanOrEqual(10)
    const mutating = LUA_API_REFERENCE.flatMap(g => g.functions.filter(f => f.mutates).map(f => `${g.global}.${f.name}`))
    for (const fn of mutating) expect(recorded, fn).toContain(RECORDED_AS[fn] ?? fn)
    for (const op of recorded) expect(mutating, op).toContain(op)
    // The reference's dry-run section names every recorded operation.
    const dryRun = read('docs/api/LUA_REFERENCE.md').split('### 3.6 Dry runs')[1]!.split('\n## ')[0]!
    for (const op of recorded) expect(dryRun, op).toContain(`\`${op}\``)
  })
})
