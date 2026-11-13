import { describe, expect, it } from 'vitest'
import { readdirSync, readFileSync, statSync, existsSync } from 'node:fs'
import { dirname, join, normalize, relative, resolve } from 'node:path'

/**
 * Nitro bundles `server/` as ES modules, so an import cycle that runs code at module evaluation
 * (e.g. `betterAuth({ hooks: { before: adminEscalationGuard } })`) fails at start-up with
 * "Cannot access '<name>' before initialization" — every request then answers 500. Unit tests
 * import modules one by one and never see it, so this test fails on any runtime import cycle.
 * `import type` is erased at build time and does not count.
 */
const webRoot = resolve(__dirname, '../../../src/frontend/web')
const serverRoot = join(webRoot, 'server')
const importRe = /(?:^|\n)\s*(?:import|export)\s(?!type\b)[^'"]*?from\s+['"]([^'"]+)['"]/g

function walk(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name)
    if (statSync(path).isDirectory()) return walk(path)
    return path.endsWith('.ts') ? [path] : []
  })
}

function resolveSpec(from: string, spec: string): string | null {
  let base: string
  if (spec.startsWith('~~/')) base = join(webRoot, spec.slice(3))
  else if (spec.startsWith('.')) base = normalize(join(dirname(from), spec))
  else return null
  for (const candidate of [`${base}.ts`, join(base, 'index.ts'), base]) {
    if (existsSync(candidate) && statSync(candidate).isFile()) return candidate
  }
  return null
}

function findCycles(graph: Map<string, string[]>): string[][] {
  const index = new Map<string, number>()
  const low = new Map<string, number>()
  const stack: string[] = []
  const onStack = new Set<string>()
  const cycles: string[][] = []
  let counter = 0
  const visit = (v: string) => {
    index.set(v, counter); low.set(v, counter); counter++
    stack.push(v); onStack.add(v)
    for (const w of graph.get(v) ?? []) {
      if (!index.has(w)) { visit(w); low.set(v, Math.min(low.get(v)!, low.get(w)!)) }
      else if (onStack.has(w)) low.set(v, Math.min(low.get(v)!, index.get(w)!))
    }
    if (low.get(v) === index.get(v)) {
      const component: string[] = []
      let w: string
      do { w = stack.pop()!; onStack.delete(w); component.push(w) } while (w !== v)
      if (component.length > 1) cycles.push(component.map(p => relative(webRoot, p)).sort())
    }
  }
  for (const v of graph.keys()) if (!index.has(v)) visit(v)
  return cycles
}

describe('server import graph', () => {
  it('has no runtime import cycles', () => {
    const graph = new Map<string, string[]>()
    for (const file of walk(serverRoot)) {
      const source = readFileSync(file, 'utf8')
      const targets = [...source.matchAll(importRe)]
        .map(m => resolveSpec(file, m[1]!))
        .filter((p): p is string => !!p && p.startsWith(serverRoot))
      graph.set(file, targets)
    }
    expect(graph.size).toBeGreaterThan(50)
    expect(findCycles(graph)).toEqual([])
  })
})
