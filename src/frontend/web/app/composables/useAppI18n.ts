import { ref, computed } from 'vue'
import { en, hu, type MessageKey, type MessageTree, type PluralForms } from '~/locales'
import { enumLabel } from '~/utils/enumLabels'

/**
 * The app's translation helper: a small composable over the JSON messages in `app/locales` (no vue-i18n). One
 * locale for the whole app, shared by every component, switched without a reload, remembered in this browser
 * (`localStorage` `heimdall_locale`; without a stored choice a Hungarian browser starts in Hungarian) and mirrored
 * to `<html lang>`.
 *
 *   const { t, tEnum } = useAppI18n()
 *   t('nav.items.tickets')                          // "Tickets" / "Hibajegyek"
 *   t('common.time.minutesAgo', { count: 3 })       // named parameters: "{count} min ago" / "{count} perce"
 *   tEnum('tickets.status', ticket.status)          // "In progress" / "Folyamatban"; unknown values via enumLabel
 *
 * A counted message is an object of plural forms (`{ "one": "{count} ticket", "other": "{count} tickets" }`) chosen
 * with `Intl.PluralRules` by `params.count`; Hungarian needs only `other` ("3 hibajegy", no plural after a numeral).
 *
 * A key missing in Hungarian falls back to English (a warning in dev builds); a key is typed against the English
 * messages, so a misspelt key fails the type check. Dates keep the app's one format (`utils/dateFormat.ts`, ISO
 * order, which Hungarian shares); its words (weekdays, "5 min ago") follow the locale. Guide:
 * `docs/guide/TRANSLATION.md`.
 */

export type SupportedLocale = 'en' | 'hu'
export type { MessageKey }

export interface LocaleDefinition {
  code: SupportedLocale
  name: string
  nativeName: string
  flag: string
}

export const SUPPORTED_LOCALES: LocaleDefinition[] = [
  { code: 'en', name: 'English', nativeName: 'English', flag: '🇬🇧' },
  { code: 'hu', name: 'Hungarian', nativeName: 'Magyar', flag: '🇭🇺' }
]

export const LOCALE_STORAGE_KEY = 'heimdall_locale'

const messages: Record<SupportedLocale, MessageTree> = { en: en as unknown as MessageTree, hu }

/** BCP 47 tag of a locale for `Intl` (number formats, plural rules). */
export const INTL_LOCALE: Record<SupportedLocale, string> = { en: 'en-GB', hu: 'hu-HU' }

const currentLocale = ref<SupportedLocale>('en')
let isInitialized = false

/**
 * The browser globals this module touches, typed without the DOM library: the date helpers import it and are also
 * compiled into the BFF (server tsconfig), where these are absent.
 */
interface BrowserGlobals {
  window?: unknown
  localStorage?: { getItem(key: string): string | null; setItem(key: string, value: string): void }
  navigator?: { language?: string }
  document?: { documentElement?: { lang: string } }
  dispatchEvent?: (event: unknown) => boolean
  CustomEvent?: new (type: string, init: { detail: unknown }) => unknown
}
const browser = globalThis as unknown as BrowserGlobals

const isSupported = (value: unknown): value is SupportedLocale => value === 'en' || value === 'hu'

function initialLocale(): SupportedLocale {
  try {
    const saved = browser.localStorage?.getItem(LOCALE_STORAGE_KEY)
    if (isSupported(saved)) return saved
  } catch {
    // Storage blocked (private window, test environment): fall through to the browser's language.
  }
  return browser.navigator?.language?.toLowerCase().startsWith('hu') ? 'hu' : 'en'
}

function ensureInitialized() {
  if (isInitialized || browser.window === undefined) return
  isInitialized = true
  currentLocale.value = initialLocale()
}

/** The current locale for code outside components (date and count helpers). Reactive when read in a render. */
export function currentAppLocale(): SupportedLocale {
  ensureInitialized()
  return currentLocale.value
}

function lookup(tree: MessageTree, key: string): string | PluralForms | undefined {
  let node: string | PluralForms | MessageTree | undefined = tree
  for (const part of key.split('.')) {
    if (node === undefined || typeof node === 'string') return undefined
    node = (node as MessageTree)[part]
  }
  if (typeof node === 'string') return node
  if (node && typeof node === 'object' && typeof (node as PluralForms).other === 'string') return node as PluralForms
  return undefined
}

const pluralRules = new Map<SupportedLocale, Intl.PluralRules>()
function pluralForm(locale: SupportedLocale, forms: PluralForms, count: number): string {
  if (count === 0 && forms.zero !== undefined) return forms.zero
  let rules = pluralRules.get(locale)
  if (!rules) pluralRules.set(locale, rules = new Intl.PluralRules(INTL_LOCALE[locale]))
  const category = rules.select(count) as keyof PluralForms
  return forms[category] ?? forms.other
}

export type MessageParams = Record<string, string | number | null | undefined>

function interpolate(text: string, params?: MessageParams): string {
  if (!params) return text
  return text.replace(/\{(\w+)\}/g, (whole, name: string) => {
    const value = params[name]
    return value === undefined || value === null ? whole : String(value)
  })
}

const warned = new Set<string>()
function warnMissing(locale: SupportedLocale, key: string) {
  if (!__HEIMDALL_DEV__ || warned.has(`${locale}:${key}`)) return
  warned.add(`${locale}:${key}`)
  console.warn(`[i18n] "${key}" has no ${locale} text; showing ${locale === 'en' ? 'the key' : 'English'}`)
}

/**
 * The text of `key` in `locale`, English when that language lacks it, the key itself when English lacks it too
 * (only possible for a key built at run time). `params.count` picks the plural form of a counted message.
 */
export function translate(locale: SupportedLocale, key: string, params?: MessageParams): string {
  let usedLocale = locale
  let found = lookup(messages[locale], key)
  if (found === undefined && locale !== 'en') {
    warnMissing(locale, key)
    usedLocale = 'en'
    found = lookup(messages.en, key)
  }
  if (found === undefined) {
    if (locale === 'en') warnMissing('en', key)
    return key
  }
  const text = typeof found === 'string' ? found : pluralForm(usedLocale, found, Number(params?.count ?? 0))
  return interpolate(text, params)
}

/** Whether `key` exists in English (the source language). */
export function hasMessage(key: string): boolean {
  return lookup(messages.en, key) !== undefined
}

/**
 * The label of an enum value the API sends (`enumText('tickets.status', 'InProgress')`) in the current locale: the
 * message `<prefix>.<value>` when there is one, else the generic {@link enumLabel} of the value (English words), so a
 * value added on the server later still reads as words. The value sent back to the API never changes.
 */
export function enumText(prefix: string, value: unknown, empty = '—'): string {
  const raw = typeof value === 'string' ? value.trim() : typeof value === 'number' ? String(value) : ''
  if (!raw) return empty
  const key = `${prefix}.${raw}`
  return hasMessage(key) ? translate(currentAppLocale(), key) : enumLabel(raw, empty)
}

export function useAppI18n() {
  ensureInitialized()

  const setLocale = (locale: SupportedLocale) => {
    if (!isSupported(locale)) return
    currentLocale.value = locale
    if (browser.window === undefined) return
    try {
      browser.localStorage?.setItem(LOCALE_STORAGE_KEY, locale)
    } catch {
      // Storage blocked: the choice lasts for this page only.
    }
    if (browser.document?.documentElement) browser.document.documentElement.lang = locale
    if (browser.CustomEvent) browser.dispatchEvent?.(new browser.CustomEvent('heimdall:locale-changed', { detail: { locale } }))
  }

  /** The current language's text of `key` (reactive: a template or computed that calls it follows a switch). */
  const t = (key: MessageKey, params?: MessageParams): string => translate(currentLocale.value, key, params)

  const intlLocale = computed(() => INTL_LOCALE[currentLocale.value])

  const formatCurrency = (amount: number, currency: 'EUR' | 'HUF' = 'EUR'): string => {
    try {
      return new Intl.NumberFormat(intlLocale.value, {
        style: 'currency',
        currency,
        currencyDisplay: 'narrowSymbol',
        maximumFractionDigits: currency === 'HUF' ? 0 : 2
      }).format(amount)
    } catch {
      return `${amount} ${currency}`
    }
  }

  const formatNumber = (value: number, decimals: number = 2): string =>
    new Intl.NumberFormat(intlLocale.value, { minimumFractionDigits: 0, maximumFractionDigits: decimals }).format(value)

  return {
    locale: computed(() => currentLocale.value),
    intlLocale,
    setLocale,
    t,
    tEnum: enumText,
    formatCurrency,
    formatNumber,
    supportedLocales: SUPPORTED_LOCALES
  }
}
