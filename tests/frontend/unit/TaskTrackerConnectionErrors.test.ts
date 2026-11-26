import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'

// Review r9 A-3: saving a connection to a private or internal address answers 400 with the reason (unless the
// deployment lists the network in `TaskTrackers:AllowedPrivateNetworks`), and the test endpoint answers only
// `{ success, message, task }` with the key, a bounded status and its category. The form keeps the server's refusal
// visible next to Save (a toast alone is gone before the administrator has read which address was refused), and the
// test row shows the server's message only.

const root = path.resolve(__dirname, '../../..')
const page = fs.readFileSync(path.join(root, 'src/frontend/web/app/pages/dashboard/integrations.vue'), 'utf-8')

describe('task tracker connections: server refusals are shown', () => {
  it('keeps the save refusal in the form, from the server message', () => {
    expect(page).toMatch(/saveError\.value = fetchErrorMessage\(err, 'The connection could not be saved\.'\)/)
    expect(page).toMatch(/v-if="saveError"[^>]*role="alert"[^>]*data-testid="integration-save-error"/)
  })

  it('clears an old refusal when the form opens again or saves again', () => {
    for (const fn of ['function startCreate', 'function startEdit', 'async function save']) {
      const body = page.slice(page.indexOf(fn), page.indexOf('\n}\n', page.indexOf(fn)))
      expect(body, fn).toContain('saveError.value = null')
    }
  })

  it('says that internal addresses need the deployment to list the network', () => {
    expect(page).toContain('TaskTrackers:AllowedPrivateNetworks')
  })

  it('shows the server\'s test message only, and the server\'s refusal when the test call fails', () => {
    expect(page).toMatch(/\{\{ testResult\[c\.id\]!\.message \}\}/)
    expect(page).toMatch(/message: fetchErrorMessage\(err, 'The test failed\.'\)/)
    expect(page).not.toMatch(/testResult\[c\.id\]!\.task/)
  })
})
