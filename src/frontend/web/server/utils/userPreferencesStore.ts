import { and, eq } from 'drizzle-orm'
import { useDb } from './db'
import { userPreference } from '../database/drizzle/schema'

/**
 * Per-user UI preferences (`auth.user_preference`, one JSON document per user and key). The BFF
 * only ever reads or writes the session user's own rows (routes use `requireSelf` / `requireUser`).
 */

export const USER_PREFERENCE_KEYS = ['telemetry-bubble-presets', 'launcher-frecency'] as const
export type UserPreferenceKey = typeof USER_PREFERENCE_KEYS[number]

/** Longest stored document (bytes of JSON). */
export const MAX_PREFERENCE_BYTES = 32_000

export async function readUserPreference<T>(userId: string, key: UserPreferenceKey): Promise<T | null> {
  const rows = await useDb()
    .select({ value: userPreference.value })
    .from(userPreference)
    .where(and(eq(userPreference.userId, userId), eq(userPreference.key, key)))
    .limit(1)
  if (!rows[0]) return null
  try {
    return JSON.parse(rows[0].value) as T
  } catch {
    return null
  }
}

export async function writeUserPreference(userId: string, key: UserPreferenceKey, value: unknown): Promise<void> {
  const json = JSON.stringify(value)
  if (json.length > MAX_PREFERENCE_BYTES) throw new Error('Preference document too large.')
  await useDb()
    .insert(userPreference)
    .values({ userId, key, value: json })
    .onConflictDoUpdate({ target: [userPreference.userId, userPreference.key], set: { value: json, updatedAt: new Date() } })
}
