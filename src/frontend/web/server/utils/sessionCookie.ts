import type { H3Event } from 'h3'
import { getCookie } from 'h3'

/** Better-Auth's session cookie name over plain HTTP (development). */
export const SESSION_COOKIE_NAME = 'better-auth.session_token'
/**
 * The same cookie when Better-Auth runs with secure cookies (any `https://` BETTER_AUTH_URL):
 * the browser only accepts it over HTTPS and Better-Auth adds this prefix.
 */
export const SECURE_SESSION_COOKIE_NAME = `__Secure-${SESSION_COOKIE_NAME}`

/**
 * The raw (`<token>.<signature>`) Better-Auth session cookie of the request, under either name.
 * Reading only the unprefixed name made every BFF->backend call anonymous behind HTTPS.
 */
export function readSessionCookie(event: H3Event): string | undefined {
  return getCookie(event, SECURE_SESSION_COOKIE_NAME) || getCookie(event, SESSION_COOKIE_NAME) || undefined
}
