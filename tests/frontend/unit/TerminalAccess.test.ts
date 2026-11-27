import { describe, it, expect } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { TERMINAL_RATE_LIMIT_WAIT_MS, TERMINAL_REFUSED_POLL_MS, describeTerminalLoadError, isDevBypass, needsTerminalPairing, terminalRetryDelayMs } from '~/utils/terminalAccess'

const repoRoot = resolve(__dirname, '../../..')

describe('kiosk terminal access messages', () => {
  it('explains a 403 from the certificate path as a station the workstation is not assigned to', () => {
    const failure = describeTerminalLoadError({ statusCode: 403, statusMessage: 'This workstation is not bound to the requested station.' }, 'L01-OP010')
    expect(failure).toEqual({ message: 'This workstation is not assigned to station L01-OP010.', notAssigned: true })
    // Without a station name the sentence names none (it read "station this station" before).
    expect(describeTerminalLoadError({ status: 403 }, '  ').message).toBe('This workstation is not assigned to this station.')
  })

  it('keeps the token message for 401 and the server text otherwise', () => {
    expect(describeTerminalLoadError({ statusCode: 401 }, 'X')).toEqual({ message: 'Station token invalid or unauthenticated.', notAssigned: false })
    expect(describeTerminalLoadError({ statusCode: 404, statusMessage: 'Machine not found' }, 'X').message).toBe('Machine not found')
    expect(describeTerminalLoadError(new Error('network'), 'X').message).toBe('Unable to load machine terminal data.')
    expect(describeTerminalLoadError(undefined, 'X').notAssigned).toBe(false)
  })

  it('a rate-limited load (429) says so with the wait, and the poll stays quiet for that long', () => {
    const limited = (retryAfter?: string) => ({ statusCode: 429, statusMessage: 'Too many refused station lookups.', response: { status: 429, headers: { get: (name: string) => (name === 'retry-after' ? retryAfter ?? null : null) } } })
    expect(describeTerminalLoadError(limited('42'), 'X')).toEqual({ message: 'Too many requests. Try again in 42 s.', notAssigned: false })
    expect(describeTerminalLoadError(limited(), 'X').message).toBe('Too many requests. Try again in a moment.')
    expect(needsTerminalPairing(429)).toBe(false)
    expect(terminalRetryDelayMs(limited('42'))).toBe(42_000)
    expect(terminalRetryDelayMs(limited())).toBe(TERMINAL_RATE_LIMIT_WAIT_MS)
    // Never a tight loop, never a wait without end.
    expect(terminalRetryDelayMs(limited('0'))).toBe(5_000)
    expect(terminalRetryDelayMs(limited('86400'))).toBe(600_000)
    // Refused credentials: the pairing form is up; the terminal asks again twice a minute, not every 4 s.
    expect(terminalRetryDelayMs({ statusCode: 401 })).toBe(TERMINAL_REFUSED_POLL_MS)
    expect(terminalRetryDelayMs({ statusCode: 403 })).toBe(TERMINAL_REFUSED_POLL_MS)
    // Everything else keeps the normal poll.
    for (const err of [{ statusCode: 404 }, { statusCode: 502 }, new Error('network'), undefined]) expect(terminalRetryDelayMs(err)).toBe(0)

    const page = readFileSync(resolve(repoRoot, 'src/frontend/web/app/pages/terminal/machine/[id].vue'), 'utf8')
    expect(page).toContain('quietUntil = Date.now() + terminalRetryDelayMs(err)')
    expect(page).toContain('if (Date.now() < quietUntil && (rateLimited || !byUser)) return')
    expect(page).toContain('fetchTerminalData(true)')
  })

  it('recognises the development bypass only from the BFF\'s authenticatedVia', () => {
    expect(isDevBypass({ workstation: { authenticatedVia: 'DevBypass' } })).toBe(true)
    expect(isDevBypass({ workstation: { authenticatedVia: 'X509Certificate' } })).toBe(false)
    expect(isDevBypass({ workstation: { authenticatedVia: 'WorkstationToken' } })).toBe(false)
    expect(isDevBypass({})).toBe(false)
    expect(isDevBypass(null)).toBe(false)
  })

  it('only refused credentials (401 / 403) ask for pairing; not found and backend errors do not', () => {
    expect(needsTerminalPairing(401)).toBe(true)
    expect(needsTerminalPairing(403)).toBe(true)
    for (const status of [404, 500, 502, 503, undefined]) expect(needsTerminalPairing(status)).toBe(false)
    const page = readFileSync(resolve(repoRoot, 'src/frontend/web/app/pages/terminal/machine/[id].vue'), 'utf8')
    expect(page.match(/v-if="needsPairing && !isAuthenticated && !loading"/g)).toHaveLength(2)
    expect(page.match(/data-testid="terminal-load-error"/g)).toHaveLength(2)
  })

  it('the terminal page uses both, shows the 403 text and a dev-mode badge in both layouts', () => {
    const page = readFileSync(resolve(repoRoot, 'src/frontend/web/app/pages/terminal/machine/[id].vue'), 'utf8')
    expect(page).toContain("from '~/utils/terminalAccess'")
    expect(page).toContain('describeTerminalLoadError(err,')
    expect(page).toContain('devBypass.value = isDevBypass(res)')
    expect(page.match(/data-testid="terminal-dev-bypass"/g)).toHaveLength(2)
    expect(page.match(/t\('kiosk\.header\.devBypass'\)/g)?.length).toBe(2)
    expect(page.match(/data-testid="terminal-auth-error"/g)).toHaveLength(2)
  })
})
