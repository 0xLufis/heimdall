import { computed, onBeforeUnmount, ref, toValue, watch, type MaybeRefOrGetter, type Ref } from 'vue'

export interface UseIncrementalListOptions {
  /** Items rendered at first (default 50). */
  pageSize?: number
  /**
   * Element at the end of the list: once it comes within `rootMargin` of the viewport the next page
   * is rendered (an IntersectionObserver; without one the "show more" control does it).
   */
  sentinel?: Ref<HTMLElement | null | undefined>
  /** Distance before the end at which the next page is added (default 600px). */
  rootMargin?: string
  /** A change of this value (filters, sort, tab) starts again from the first page. */
  resetKey?: MaybeRefOrGetter<unknown>
}

/** How many items to show: a whole number of pages, never fewer than one page nor more than `total`. */
export function incrementalLimit(total: number, pages: number, pageSize: number): number {
  const size = Math.max(1, Math.floor(pageSize))
  return Math.min(Math.max(0, total), Math.max(1, Math.floor(pages)) * size)
}

/**
 * Renders a long list a page at a time: the first `pageSize` items at once, the next page whenever
 * the end of the list nears the viewport (or on `showMore()`). The first paint of a list of
 * hundreds of heavy rows costs one page instead of all of them; sorting and filtering still apply to
 * the whole list (pass the processed list as `items`).
 */
export function useIncrementalList<T>(items: MaybeRefOrGetter<readonly T[]>, options: UseIncrementalListOptions = {}) {
  const pageSize = options.pageSize ?? 50
  const pages = ref(1)

  const total = computed(() => toValue(items).length)
  const limit = computed(() => incrementalLimit(total.value, pages.value, pageSize))
  const visible = computed(() => {
    const list = toValue(items)
    return list.length > limit.value ? list.slice(0, limit.value) : list
  })
  const remaining = computed(() => Math.max(0, total.value - limit.value))

  const showMore = () => {
    if (remaining.value > 0) pages.value++
  }
  const reset = () => {
    pages.value = 1
  }

  if (options.resetKey !== undefined) {
    watch(() => toValue(options.resetKey), reset)
  }

  let observer: IntersectionObserver | null = null
  if (options.sentinel && typeof window !== 'undefined' && typeof IntersectionObserver !== 'undefined') {
    observer = new IntersectionObserver((entries) => {
      if (entries.some(e => e.isIntersecting)) showMore()
    }, { rootMargin: options.rootMargin ?? '600px' })
    // The sentinel stays in view while a short page is added: observe again after each page so the
    // observer reports it once more (it only reports changes).
    watch([options.sentinel, limit], ([el]) => {
      observer?.disconnect()
      if (el) observer?.observe(el)
    }, { flush: 'post', immediate: true })
  }

  onBeforeUnmount(() => {
    observer?.disconnect()
    observer = null
  })

  return { visible, remaining, total, showMore, reset }
}
