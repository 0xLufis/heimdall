/**
 * Page skeleton shapes. Each dashboard route maps to the shape of its loaded layout, so the
 * placeholder shown while it loads (server render, client navigation, reload) has roughly the
 * final dimensions and nothing jumps when the content arrives.
 */
export type PageSkeletonVariant = 'overview' | 'table' | 'cards' | 'detail' | 'workbench' | 'charts' | 'form' | 'canvas'

export const PAGE_SKELETON_VARIANTS: readonly PageSkeletonVariant[] = ['overview', 'table', 'cards', 'detail', 'workbench', 'charts', 'form', 'canvas']

/** Exact routes first, then prefixes (longest first); `:id` stands for one dynamic segment. */
const ROUTE_SKELETONS: ReadonlyArray<readonly [pattern: string, variant: PageSkeletonVariant]> = [
  ['/dashboard', 'overview'],
  ['/dashboard/overview', 'overview'],
  ['/dashboard/tickets', 'table'],
  ['/dashboard/tickets/new', 'form'],
  ['/dashboard/tickets/templates', 'workbench'],
  ['/dashboard/tickets/templates/:id', 'detail'],
  ['/dashboard/tickets/:id', 'detail'],
  ['/dashboard/delegations', 'workbench'],
  ['/dashboard/personnel-groups', 'table'],
  ['/dashboard/personnel-groups/:id', 'detail'],
  ['/dashboard/dedications', 'table'],
  ['/dashboard/tasks', 'cards'],
  ['/dashboard/tasks/overview', 'overview'],
  ['/dashboard/tasks/:id', 'detail'],
  ['/dashboard/escalations', 'cards'],
  ['/dashboard/escalations/matrix', 'table'],
  ['/dashboard/integrations', 'cards'],
  ['/dashboard/machines', 'table'],
  ['/dashboard/machines/:id', 'detail'],
  ['/dashboard/machine-groups', 'cards'],
  ['/dashboard/machine-groups/:id', 'detail'],
  ['/dashboard/clients', 'table'],
  ['/dashboard/clients/:id', 'detail'],
  ['/dashboard/inventory', 'table'],
  ['/dashboard/inventory/new', 'form'],
  ['/dashboard/inventory/suppliers', 'table'],
  ['/dashboard/inventory/suppliers/:id', 'detail'],
  ['/dashboard/inventory/:id', 'detail'],
  ['/dashboard/map', 'canvas'],
  ['/dashboard/telemetry', 'charts'],
  ['/dashboard/telemetry/stream', 'charts'],
  ['/dashboard/telemetry/templates', 'workbench'],
  ['/dashboard/telemetry/configure', 'workbench'],
  ['/dashboard/analytics', 'charts'],
  ['/dashboard/analytics/alert-rules', 'charts'],
  ['/dashboard/analytics/alert-rules/:id', 'detail'],
  ['/dashboard/scripts', 'workbench'],
  ['/dashboard/scripts/access-requests', 'table'],
  ['/dashboard/scripts/:id', 'detail'],
  ['/dashboard/templates', 'workbench'],
  ['/dashboard/users', 'table'],
  ['/dashboard/users/:id', 'detail'],
  ['/dashboard/admin/pki/certificates', 'cards'],
  ['/dashboard/admin/pki/certificates/:id', 'detail'],
  ['/dashboard/plugins', 'table'],
  ['/dashboard/organizations', 'table'],
  ['/dashboard/organizations/:id', 'detail'],
  ['/dashboard/security-groups', 'table'],
  ['/dashboard/admin/pki', 'table'],
  ['/dashboard/admin/system-settings', 'form'],
  ['/dashboard/settings', 'form'],
  ['/dashboard/help', 'form'],
  ['/dashboard/search', 'table'],
]

function matches(pattern: string, path: string): boolean {
  const p = pattern.split('/')
  const s = path.split('/')
  return p.length === s.length && p.every((seg, i) => seg === ':id' ? s[i] !== '' : seg === s[i])
}

function findRouteSkeleton(path: string): PageSkeletonVariant | undefined {
  const clean = (path.split(/[?#]/)[0] || '/').replace(/\/+$/, '') || '/'
  const exact = ROUTE_SKELETONS.find(([pattern]) => !pattern.includes(':') && pattern === clean)
  if (exact) return exact[1]
  return ROUTE_SKELETONS.find(([pattern]) => pattern.includes(':') && matches(pattern, clean))?.[1]
}

/** The skeleton shape for a route path (query and hash ignored); unknown dashboard pages get a table. */
export function resolvePageSkeleton(path: string): PageSkeletonVariant {
  return findRouteSkeleton(path) ?? 'table'
}

/** Whether a route has its own entry (rather than the table fallback); every dashboard page should. */
export function isRegisteredSkeletonRoute(path: string): boolean {
  return findRouteSkeleton(path) !== undefined
}

/** Deterministic placeholder widths (no randomness: the server and client render must match). */
const WIDTHS = ['w-3/4', 'w-1/2', 'w-2/3', 'w-2/5', 'w-5/6', 'w-1/3', 'w-3/5'] as const
export function skeletonWidth(row: number, column = 0): string {
  return WIDTHS[(row * 3 + column * 5) % WIDTHS.length]!
}
