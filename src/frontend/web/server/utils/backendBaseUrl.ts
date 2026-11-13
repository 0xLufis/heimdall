/**
 * Base URL of the .NET backend. Kept in its own module without imports: server utilities that
 * `server/utils/auth.ts` loads at start-up (adminGuard -> adminRoleDelegation) need it, and taking
 * it from `backendProxy.ts` (which imports `auth`) closed an import cycle that crashed the BFF with
 * "Cannot access 'adminEscalationGuard' before initialization".
 */
export function backendBaseUrl(): string {
  return (process.env.BACKEND_API_URL || 'http://localhost:5099').replace(/\/+$/, '')
}
