import { describe, it, expect } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { genericTemplateErrorMessage } from '~/utils/genericTemplateErrors'

// Generic template codes are unique across the organisation's own and the shared (global) templates.
describe('generic template errors', () => {
  it('explains a code clash as own-or-global', () => {
    const err = { statusCode: 409, data: { error: "A template with code 'MOTOR-STD' already exists." } }
    expect(genericTemplateErrorMessage(err, 'x')).toBe("The code 'MOTOR-STD' is already used by a template of your organisation or by a shared (global) template. Choose another code.")
  })

  it('keeps other conflicts and errors as the backend said them', () => {
    expect(genericTemplateErrorMessage({ statusCode: 409, data: { error: 'Circular template inheritance detected.' } }, 'x')).toBe('Circular template inheritance detected.')
    expect(genericTemplateErrorMessage({ statusCode: 400, data: { error: 'Bad schema' } }, 'x')).toBe('Bad schema')
    expect(genericTemplateErrorMessage({}, 'Failed to create template')).toBe('Failed to create template')
  })

  it('no longer names the removed RecipeDocument type in the templates page', () => {
    const page = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/dashboard/telemetry/templates.vue'), 'utf8')
    expect(page).not.toContain('RecipeDocument')
  })
})
