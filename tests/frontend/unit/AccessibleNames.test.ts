import { describe, it, expect } from 'vitest'

describe('accessible names (UI review r8, I1)', () => {
  it('every checkbox and text input on the reviewed admin pages has a name', async () => {
    const fs = await import('node:fs')
    const path = await import('node:path')
    const app = path.resolve(__dirname, '../../../src/frontend/web/app')
    const files = ['pages/dashboard/admin/system-settings.vue', 'pages/dashboard/telemetry/configure.vue', 'pages/dashboard/telemetry/templates.vue', 'pages/dashboard/security-groups.vue']
    const unnamed: string[] = []
    for (const file of files) {
      const text = fs.readFileSync(path.join(app, file), 'utf-8')
      // Each <input type="checkbox"> / <Input> tag (up to its closing '>' or '/>'), unless a <label> wraps it.
      for (const m of text.matchAll(/<(input|Input)\b([^>]*?)\/?>/gs)) {
        const attrs = m[2]!
        if (/type="(file|hidden)"/.test(attrs)) continue
        if (/(aria-label|:aria-label|aria-labelledby|\bid|:id)=/.test(attrs)) continue
        const before = text.slice(Math.max(0, m.index! - 300), m.index!)
        if (/<label\b[^>]*>(?![\s\S]*<\/label>)[\s\S]*$/.test(before)) continue
        unnamed.push(`${file}: ${attrs.trim().slice(0, 80)}`)
      }
    }
    expect(unnamed).toEqual([])
  })
})
