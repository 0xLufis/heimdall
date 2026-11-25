import { onBeforeUnmount, readonly, ref } from 'vue'
import type { RouteLocationNormalized } from 'vue-router'
import { resolvePageSkeleton, type PageSkeletonVariant } from '~/utils/pageSkeleton'

/** The layout the route-level skeleton belongs to; navigations into other layouts get none. */
export const SKELETON_LAYOUT = 'shadcn-dashboard'

type RouteLike = Pick<RouteLocationNormalized, 'path'> & { meta?: Record<string, unknown> }

/**
 * Whether a navigation shows the target page's skeleton while it loads: only a move to another
 * page of the dashboard layout (a query or hash change on the same page keeps the page on screen).
 */
export function shouldShowRouteSkeleton(to: RouteLike, from: RouteLike): boolean {
  if (to.path === from.path) return false
  const layout = to.meta?.layout
  if (layout !== undefined && layout !== null) return layout === SKELETON_LAYOUT
  return to.path === '/dashboard' || to.path.startsWith('/dashboard/')
}

/** Route-loading state as a small state machine, kept free of Nuxt so it can be tested directly. */
export function createRouteSkeletonState() {
  const active = ref(false)
  const variant = ref<PageSkeletonVariant>('table')
  const targetPath = ref<string | null>(null)

  function start(to: RouteLike, from: RouteLike) {
    if (!shouldShowRouteSkeleton(to, from)) return
    targetPath.value = to.path
    variant.value = resolvePageSkeleton(to.path)
    active.value = true
  }

  function end() {
    active.value = false
    targetPath.value = null
  }

  return { active: readonly(active), variant: readonly(variant), targetPath: readonly(targetPath), start, end }
}

/**
 * Route-level skeleton for the dashboard layout: from the moment a navigation to another dashboard
 * page starts (middleware, page chunk, async setup) until Nuxt reports the page loaded, the layout
 * shows the target page's skeleton instead of the old page. The first load shows the SPA loading template
 * (app/spa-loading-template.html) and then the page's own skeleton, not this one. The router hooks are attached in
 * the app only (`import.meta.client`; unit tests use the state alone).
 */
export function useRouteSkeleton() {
  const state = createRouteSkeletonState()
  if (import.meta.client) {
    const nuxtApp = useNuxtApp()
    const router = useRouter()
    const unsubscribe = [
      router.beforeEach((to, from) => { state.start(to, from) }),
      router.afterEach((_to, _from, failure) => { if (failure) state.end() }),
      router.onError(() => state.end()),
      nuxtApp.hook('page:finish', () => state.end()),
      nuxtApp.hook('page:loading:end', () => state.end()),
      nuxtApp.hook('app:error', () => state.end())
    ]
    onBeforeUnmount(() => unsubscribe.forEach(off => off()))
  }
  return state
}
