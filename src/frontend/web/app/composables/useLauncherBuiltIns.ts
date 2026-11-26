import type { LauncherMatchContext, LauncherProvider } from '~/types/launcher'
import type { LuaUiExtension } from '~/types/lua'
import { navMenu, navMenuBottom } from '~/constants/menus'
import { useAuthSession } from '~/composables/useAuthSession'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { useLauncherFrecency } from '~/composables/useLauncherFrecency'
import { useLauncherProviders } from '~/composables/useLauncherProviders'
import { createEntitySearchClient } from '~/utils/launcher/entitySearch'
import { createEntityProviders } from '~/utils/launcher/entityProviders'
import { createTasksProvider } from '~/utils/launcher/tasksProvider'
import { taskBoardApi } from '~/utils/taskTracking'
import {
  builtInCommands, createCalculatorProvider, createCommandsProvider, createHelpProvider, createPageContextProvider,
  createPagesProvider, createRecentProvider, launcherPagesFromNav
} from '~/utils/launcher/localProviders'
import { createLuaActionsProvider } from '~/utils/launcher/luaActionsProvider'

/**
 * Registers the built-in launcher providers (entities, pages, commands, calculator, help, recent,
 * current page, Lua actions) for the lifetime of the calling component (the launcher dialog; call
 * it once), and returns the match context the launcher runs with.
 */
export function useLauncherBuiltIns() {
  const colorMode = useColorMode()
  const { signOut } = useAuthSession()
  const { isModuleEnabled } = useFeatureFlags()
  const { checkCapability } = useRbacPermission()
  const { register } = useLauncherProviders()
  const { context, frecency, userName } = useLauncherMatchContext()

  // A plain string signature: the typed-route inference of `$fetch` explodes on a computed URL.
  const fetchJson = $fetch as unknown as <T = unknown>(url: string, options?: { signal?: AbortSignal; method?: 'GET' | 'POST'; body?: Record<string, unknown> }) => Promise<T>
  const client = createEntitySearchClient((url, { signal }) => fetchJson(url, { signal }))
  const providers: LauncherProvider[] = [
    ...createEntityProviders(client),
    // Tasks are not in the global search: the mention picker's endpoint finds them by key and title.
    createTasksProvider((q, limit) => taskBoardApi.mentionTargets(q, ['task'], limit)),
    createPagesProvider(() => launcherPagesFromNav(navMenu, navMenuBottom, {
      isModuleEnabled: m => isModuleEnabled(m as Parameters<typeof isModuleEnabled>[0]),
      can: c => checkCapability(c)
    })),
    createCommandsProvider(() => builtInCommands({
      toggleTheme: () => { colorMode.preference = colorMode.value === 'dark' ? 'light' : 'dark' },
      signOut: () => signOut(),
      userName
    })),
    createLuaActionsProvider({
      // Everyone may open the launcher; a caller who may not list Lua extensions just gets none.
      list: () => $fetch<LuaUiExtension[]>('/api/v1/lua/ui-extensions').catch(() => []),
      invoke: id => fetchJson<{ success: boolean; output?: string; error?: string | null }>(`/api/v1/lua/ui-extensions/${encodeURIComponent(id)}/invoke`, { method: 'POST', body: { context: { source: 'launcher' } } })
    }),
    createCalculatorProvider(),
    createHelpProvider(),
    createRecentProvider(),
    createPageContextProvider()
  ]
  for (const provider of providers) register(provider)

  return { context, frecency }
}

/**
 * The match context of the launcher (current page, user, modules, frecency), also used by the
 * full results page to build the same results without registering anything.
 */
export function useLauncherMatchContext() {
  const route = useRoute()
  const { user } = useAuthSession()
  const { isModuleEnabled } = useFeatureFlags()
  const frecency = useLauncherFrecency()
  const userName = () => (user.value?.name as string | undefined) || undefined
  const context = (): Omit<LauncherMatchContext, 'scoped'> => ({
    currentRoute: route.fullPath,
    origin: typeof window !== 'undefined' ? window.location.origin : '',
    userName: userName(),
    isModuleEnabled: m => isModuleEnabled(m),
    frecency: frecency.boost,
    recent: frecency.recent
  })
  return { context, frecency, userName }
}
