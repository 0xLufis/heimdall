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
