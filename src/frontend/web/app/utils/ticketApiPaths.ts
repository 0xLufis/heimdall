/**
 * Path of one ticket on the BFF (`/api/tickets/:id`), with the id URL-encoded.
 *
 * Typed as plain `string` on purpose: Nitro's typed `$fetch` resolves a template literal such as
 * `/api/tickets/${id}` to the GET-only sibling routes (`stoppage-stats`, `settings`), which rejects
 * `method: 'PATCH'` at compile time although `[id].patch.ts` exists.
 */
export function ticketApiPath(ticketId: string): string {
  return `/api/tickets/${encodeURIComponent(ticketId)}`
}
