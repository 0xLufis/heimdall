import type { LauncherProvider, LauncherResult, LauncherRunContext } from '~/types/launcher'
import type { LuaUiExtension } from '~/types/lua'

/**
 * Lua UI extensions as launcher commands (Vue-free, unit-tested): every `ActionButton` extension a
 * tenant registered (`/api/v1/lua/ui-extensions`) can be run from the launcher's command scope.
 * The list is fetched once per `ttlMs` and shared by every query; running one invokes the
 * extension's handler and reports its output.
 */

export const LUA_ACTIONS_TTL_MS = 60_000

export interface LuaActionsSource {
  list: () => Promise<LuaUiExtension[]>
  invoke: (extensionId: string) => Promise<{ success: boolean; output?: string; error?: string | null }>
}

export function luaActionResult(extension: LuaUiExtension, source: LuaActionsSource): LauncherResult {
  const icon = /^i-[a-z0-9-]+$/.test(extension.icon || '') ? extension.icon : 'i-lucide-code-2'
  return Object.freeze({
    id: `lua:${extension.id}`,
    providerId: 'lua-actions',
    kind: 'command' as const,
    title: extension.title,
    subtitle: extension.description || `Lua action · ${extension.targetZone}`,
    icon,
    score: 0,
    searchFields: [extension.title, extension.description ?? '', 'lua script automation'].filter(Boolean),
    frecencyKey: `command:lua-${extension.id}`,
    actions: [{
      id: 'run',
      label: 'Run Lua action',
      icon: 'i-lucide-play',
      run: async (ctx: LauncherRunContext) => {
        try {
          const res = await source.invoke(extension.id)
          if (res.success) ctx.notify(res.output?.trim() ? `${extension.title}: ${res.output.trim().slice(0, 200)}` : `${extension.title} ran.`)
          else ctx.notify(`${extension.title} failed: ${res.error || 'unknown error'}`, 'error')
        } catch {
          ctx.notify(`${extension.title} could not be run.`, 'error')
        }
      }
    }]
  })
}

export function createLuaActionsProvider(source: LuaActionsSource, now: () => number = Date.now, ttlMs = LUA_ACTIONS_TTL_MS): LauncherProvider {
  let cache: { at: number; promise: Promise<LuaUiExtension[]> } | null = null
  const load = () => {
    if (cache && now() - cache.at < ttlMs) return cache.promise
    const promise = source.list().then(list => (Array.isArray(list) ? list.filter(e => e && e.extensionType === 'ActionButton' && e.id && e.title) : []))
    cache = { at: now(), promise }
    promise.catch(() => {
      if (cache?.promise === promise) cache = null
    })
    return promise
  }
  return {
    id: 'lua-actions',
    label: 'Lua actions',
    scope: 'commands',
    remote: true,
    weight: 0.75,
    minQueryLength: 3,
    order: 75,
    match: () => load().then(list => list.map(e => luaActionResult(e, source)))
  }
}
