import { defineNuxtPlugin } from '#app'
import { LOCALE_STORAGE_KEY, useAppI18n, type SupportedLocale } from '~/composables/useAppI18n'

/**
 * Starts the app in the remembered language (`useAppI18n`), sets `<html lang>` before the first render, and follows a
 * switch made in another tab of this browser (the `storage` event), so every open tab shows one language.
 */
export default defineNuxtPlugin(() => {
  const { locale, setLocale } = useAppI18n()
  document.documentElement.lang = locale.value

  window.addEventListener('storage', (event) => {
    if (event.key !== LOCALE_STORAGE_KEY) return
    const next = event.newValue as SupportedLocale | null
    if (next && next !== locale.value) setLocale(next)
  })
})
