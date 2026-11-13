import { defineEventHandler, getMethod, createError } from 'h3'
import { proxyToBackend } from '../../utils/backendProxy'
import { requirePolicy } from '../../utils/authz'

/**
 * Skills catalogue and personnel qualifications, stored by the backend (`SkillsController`,
 * per-organisation catalogue plus shared entries; categories travel by name). Pass-through as the
 * caller for the routes below; writes need SkillsManagement here and in the backend.
 *
 *   GET    catalog                  POST catalog       PUT catalog/{id}   DELETE catalog/{id}
 *   GET    user?userId=             POST user          DELETE user/{personnelSkillId}
 */
const GUID = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
const ROUTES: Array<{ method: string; pattern: RegExp; write: boolean }> = [
  { method: 'GET', pattern: /^catalog$/, write: false },
  { method: 'POST', pattern: /^catalog$/, write: true },
  { method: 'PUT', pattern: new RegExp(`^catalog/${GUID}$`, 'i'), write: true },
  { method: 'DELETE', pattern: new RegExp(`^catalog/${GUID}$`, 'i'), write: true },
  { method: 'GET', pattern: /^user$/, write: false },
  { method: 'POST', pattern: /^user$/, write: true },
  { method: 'DELETE', pattern: new RegExp(`^user/${GUID}$`, 'i'), write: true }
]

export default defineEventHandler(async (event) => {
  const raw = event.context.params?.path
  const path = (Array.isArray(raw) ? raw.join('/') : raw || '').replace(/^\/+|\/+$/g, '')
  const method = getMethod(event)
  const route = ROUTES.find(r => r.method === method && r.pattern.test(path))
  if (!route) throw createError({ statusCode: 404, statusMessage: `Unknown skills route: ${method} ${path}` })
  if (route.write) await requirePolicy(event, 'SkillsManagement')
  return proxyToBackend(event, 'v1/skills', path, 'SkillsProxy')
})
