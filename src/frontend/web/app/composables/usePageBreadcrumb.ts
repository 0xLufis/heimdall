import { computed, onBeforeUnmount, ref, toValue, watch, type MaybeRefOrGetter, type Ref } from 'vue'
import { useRoute } from 'vue-router'

/**
 * Names for the layout's breadcrumb and the document title on routes whose last path segment is an
 * id. The layout header builds its trail from the URL; a detail page registers what its entity is
 * called, so the trail reads "Machines > L01-OP100" instead of "Machines > 008ed0dd-…".
 *
 *   usePageBreadcrumb(() => station.value?.displayName)            // label of the current path
 *   usePageBreadcrumb(() => name, { title: () => `${name} · Machines` })
 *
 * The map is keyed by path, so a label survives a query / tab change and is dropped when the page
 * unmounts. Fixed segments take the name their screen has in the sidebar (the header passes the
 * menu's titles), so `/dashboard/clients` reads "Client PCs".
 */

const fallbackLabels = ref<Record<string, string>>({})

/** Request-scoped under Nuxt (no cross-request leak on the server); a module ref in unit tests. */
export function breadcrumbLabels(): Ref<Record<string, string>> {
  // `useState` is a Nuxt auto-import; under vitest it does not exist.
  if (typeof useState === 'function') {
    try {
      return useState<Record<string, string>>('page-breadcrumb-labels', () => ({}))
    } catch {
      // Outside a Nuxt context.
    }
  }
  return fallbackLabels
}

export interface BreadcrumbLink { title: string; href: string }

const titleCase = (segment: string) =>
  segment.replace(/-/g, ' ').split(' ').map(word => word.charAt(0).toUpperCase() + word.slice(1).toLowerCase()).join(' ')

const ID_SEGMENT = /^[0-9a-f]{8}-[0-9a-f]{4}-|^\d+$/i

/** The trail's own words in the current language (the layout passes them from the `nav` messages); English without. */
export interface BreadcrumbWords {
  home?: string
  details?: string
  /** Names of fixed route words (`new`, `monitor`) that are no sidebar entry. */
  segments?: Readonly<Record<string, string>>
}

/** Breadcrumb trail of a path (query and hash are page state, not a level). Vue-free, unit-tested. */
export function buildBreadcrumbTrail(
  path: string,
  labels: Readonly<Record<string, string>> = {},
  sectionTitles: Readonly<Record<string, string>> = {},
  words: BreadcrumbWords = {}
): BreadcrumbLink[] {
  const clean = (path.split(/[?#]/)[0] || '/')
  const home: BreadcrumbLink = { title: words.home ?? 'Home', href: '/' }
  if (clean === '/') return [home]
  const segments = clean.split('/').filter(Boolean)
  const trail = segments.map((segment, index) => {
    const href = `/${segments.slice(0, index + 1).join('/')}`
    let decoded = segment
    try { decoded = decodeURIComponent(segment) } catch { /* keep the raw segment */ }
    const title = labels[href]
      || sectionTitles[href]
      // An id nobody named yet: a neutral word instead of a UUID in the trail.
      // A route word (kebab-case) is title-cased; anything else is a reference and is shown as it is.
      || (ID_SEGMENT.test(decoded)
        ? (words.details ?? 'Details')
        : /^[a-z][a-z-]*$/.test(decoded) ? (words.segments?.[decoded] ?? titleCase(decoded)) : decoded)
    return { title, href }
  })
  return [home, ...trail]
}

export interface PageBreadcrumbOptions {
  /** Path the label belongs to (default: the current route's path). */
  path?: MaybeRefOrGetter<string | null | undefined>
  /** Document title (default: `<label> · Heimdall`). */
  title?: MaybeRefOrGetter<string | null | undefined>
}

export function usePageBreadcrumb(label: MaybeRefOrGetter<string | null | undefined>, options: PageBreadcrumbOptions = {}) {
  const labels = breadcrumbLabels()
  const route = useRoute() as { path?: string } | undefined
  const path = computed(() => {
    const explicit = options.path !== undefined ? toValue(options.path) : null
    const raw = explicit || route?.path || ''
    return raw.length > 1 ? raw.replace(/\/+$/, '') : raw
  })
  const text = computed(() => (toValue(label) || '').trim())
  let registered = ''

  const drop = () => {
    if (!registered || !(registered in labels.value)) return
    const next = { ...labels.value }
    delete next[registered]
    labels.value = next
    registered = ''
  }

  watch([path, text], ([p, t]) => {
    if (registered && registered !== p) drop()
    if (!p || !t) return
    registered = p
    if (labels.value[p] !== t) labels.value = { ...labels.value, [p]: t }
  }, { immediate: true })

  onBeforeUnmount(drop)

  const documentTitle = computed(() => {
    const explicit = options.title !== undefined ? toValue(options.title) : null
    const base = (explicit || text.value || '').trim()
    return base ? `${base} · Heimdall` : 'Heimdall'
  })
  if (typeof useHead === 'function') {
    try {
      useHead({ title: documentTitle })
    } catch {
      // Outside a Nuxt context.
    }
  }

  return { documentTitle }
}
