/**
 * Whether a user's suspension is in force: `banned` set and no expiry, or an expiry still ahead. Better-Auth's admin
 * plugin lifts an expired ban only when the user next signs in, so an expired one must not count meanwhile.
 * Shared by the session check (`requestSession.ts`) and Identity Studio (`studioWriteGuard.ts`).
 */
export function isBanActive(user: { banned?: boolean | null; banExpires?: Date | string | number | null } | null | undefined, now = Date.now()): boolean {
  if (user?.banned !== true) return false
  if (user.banExpires === null || user.banExpires === undefined) return true
  const expires = new Date(user.banExpires).getTime()
  return Number.isNaN(expires) || expires > now
}

/**
 * A session of a suspended user reads as no session (security review r10 B-2): a ban that did not delete the
 * sessions (a timed ban, a flag written outside Better-Auth) must not leave the app signed in.
 */
export async function withoutBannedSession(res: Response): Promise<Response> {
  if (res.status !== 200 || !(res.headers.get('content-type') ?? '').includes('application/json')) return res
  const text = await res.clone().text()
  let body: { user?: { banned?: boolean | null; banExpires?: string | null } } | null = null
  try {
    body = JSON.parse(text)
  } catch {
    return res
  }
  if (!isBanActive(body?.user)) return res
  return new Response(JSON.stringify(null), { status: 200, headers: { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' } })
}
