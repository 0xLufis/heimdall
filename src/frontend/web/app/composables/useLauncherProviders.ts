import { getCurrentScope, onScopeDispose, shallowRef, triggerRef } from 'vue'
import type { LauncherProvider } from '~/types/launcher'

/**
 * Registry of launcher providers ("runners"). The built-in ones are registered by the launcher
 * dialog; a page or a plugin adds its own with `useLauncherProviders().register(provider)` while it
 * is mounted (the registration ends with the calling component), or with
 * `registerLauncherProvider` for the lifetime of the app.
 *
 * The list is module-level on purpose: one registry per browser tab, read by the one launcher.
 * A provider registered under an id that already exists replaces it.
 */

const providers = shallowRef<LauncherProvider[]>([])

/** Adds (or replaces, by id) a provider; returns the function that removes it again. */
export function registerLauncherProvider(provider: LauncherProvider): () => void {
  providers.value = [...providers.value.filter(p => p.id !== provider.id), provider]
  return () => {
    const next = providers.value.filter(p => p !== provider)
    if (next.length !== providers.value.length) providers.value = next
  }
}

export function useLauncherProviders() {
  /** Registers `provider` until the calling component (effect scope) is disposed. */
  const register = (provider: LauncherProvider) => {
    const unregister = registerLauncherProvider(provider)
    if (getCurrentScope()) onScopeDispose(unregister)
    return unregister
  }
  return { providers, register, refresh: () => triggerRef(providers) }
}
