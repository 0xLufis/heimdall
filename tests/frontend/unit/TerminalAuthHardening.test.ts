import { describe, it, expect, vi, afterEach } from 'vitest'

const state = vi.hoisted(() => ({ sessionUser: undefined as any }))

vi.mock('~~/server/utils/authHelper', () => ({
  resolveSessionUser: vi.fn(async () => state.sessionUser)
}))
import {
  matchTerminalToken,
  parseTerminalTokenEntry,
  requireTerminalAuth,
  assertTerminalStationAccess
} from '~~/server/utils/terminalAuth'
// One exporting module per name: Nuxt auto-imports server/utils and warns on duplicates.
import { isExplicitDevMode, isTerminalAuthBypassEnabled } from '~~/server/utils/devMode'
import {
  isTrustedProxyAddress,
  parseForwardedCertificate,
  clearWorkstationIdentityCache
} from '~~/server/utils/terminalCertAuth'
import { resetBffConfigurationErrorLog } from '~~/server/utils/bffConfigurationError'

// Self-signed fixture (validity 2026-2126): SAN DNS:IPC-L03-CONVEYOR-MAIN, URI:urn:heimdall:machine:HW-IPC-L03-CONVEYOR-MAIN.
// Chain validation and mapping happen in the backend PKI (tested in PkiTrustAndMappingTests); here $fetch is mocked.
const WORKSTATION_PEM = `-----BEGIN CERTIFICATE-----
MIIDdjCCAl6gAwIBAgIUCKO+Ske7BESvCVTnBfzXIzrlbRAwDQYJKoZIhvcNAQEL
BQAwIDEeMBwGA1UEAwwVSVBDLUwwMy1DT05WRVlPUi1NQUlOMCAXDTI2MTExMjAy
MjYyMloYDzIxMjYxMDE5MDIyNjIyWjAgMR4wHAYDVQQDDBVJUEMtTDAzLUNPTlZF
WU9SLU1BSU4wggEiMA0GCSqGSIb3DQEBAQUAA4IBDwAwggEKAoIBAQCX95eU6oad
0DLE3I2jT0T8864sBpVjt5raqH4IkjaS5Kk4ehaPkA5y/fZlc2VZc0pCdjYkWqFQ
8Oa53GXCSkrduTQLXwzaXnupJaz1dKM1wRDsOGlMJXNKLpKmqgTHkeWJH5fntevR
jAETqfCwMuBVSL3geAEZVoEjKhzXjHXynyLs+iAoJqaiIGVxMUk0b+ZzMkNI/LHd
fKG/K6T91qAiCHk9Efout5ulbBdrbNKVUH1R3E4m7xpVEkHNY4l6Cz7tQzn7Ykxk
GTrcNDJHHk7FFB0+bCRBoGuUMCKHvmUdj88X9oX5C5c/ZRIE13ThaP8IVoLoSaLC
sBcMaRtOWh3ZAgMBAAGjgaUwgaIwHQYDVR0OBBYEFIXdI4jfcZyw5/xg7YOJEN17
bXz6MB8GA1UdIwQYMBaAFIXdI4jfcZyw5/xg7YOJEN17bXz6MA8GA1UdEwEB/wQF
MAMBAf8wTwYDVR0RBEgwRoIVSVBDLUwwMy1DT05WRVlPUi1NQUlOhi11cm46aGVp
bWRhbGw6bWFjaGluZTpIVy1JUEMtTDAzLUNPTlZFWU9SLU1BSU4wDQYJKoZIhvcN
AQELBQADggEBABmHzw66ce3/NZRKHF7CU3Pe3vwF5BqxncTTPMp4TZ76c7LS+tV5
ofXHae3omphEmWE86T14p8mDbGa/JpezBR2mS4pcnsk0K8LjFmz06+9vIfiSEiny
I4Mj4P6i1K8niVleA0IvIOmqpFsN7HnU/C3UD67LiGxPYtBlxCeNu+oWlOZCX1Jc
LI7J18jNB+DhqficBrACguWaKdXC/u0dfgOChOLlE2x0nA2mslQmfGt7LigTBqNu
mplY6+d2l+xM6wynbR0OhfVs2QHZwzmBzycBzfZhfB1UleDRysoDPnFnzfwlnuPO
/DRl9e1CHE+q8VgVAM+syn2/O4Thc9Asl0E=
-----END CERTIFICATE-----`

const ORIGINAL = { ...process.env }
afterEach(() => {
  process.env = { ...ORIGINAL }
  state.sessionUser = undefined
  clearWorkstationIdentityCache()
  delete (globalThis as any).$fetch
})

function prodLike() {
  delete process.env.VITEST
  delete process.env.HEIMDALL_ENABLE_DEV
  delete process.env.HEIMDALL_TERMINAL_DEV_BYPASS
  delete process.env.HEIMDALL_TERMINAL_TOKENS
  delete process.env.HEIMDALL_TRUST_CLIENT_CERT_HEADER
  delete process.env.HEIMDALL_TRUSTED_PROXIES
  delete process.env.HEIMDALL_CLIENT_CERT_HEADER
  process.env.NODE_ENV = 'development' // non-production NODE_ENV alone must NOT enable dev bypasses
}

function kioskEvent(headers: Record<string, string> = {}, remoteAddress = '10.0.5.20', path = '/api/terminal/machine/LINE-03-OP010') {
  return {
    context: {},
    headers: new Headers(headers),
    node: { req: { headers, method: 'GET', socket: { remoteAddress } }, res: {} },
    path
  } as any
}

describe('terminal workstation authentication', () => {
  it('no longer accepts arbitrary 4+ character tokens', () => {
    prodLike()
    expect(matchTerminalToken('abcd')).toBeNull()
    expect(matchTerminalToken('anything-long-enough-here')).toBeNull()
  })

  it('rejects the demo kiosk tokens outside explicit dev mode', () => {
    prodLike()
    expect(isExplicitDevMode()).toBe(false)
    expect(matchTerminalToken('kiosk-token-op10')).toBeNull()
    expect(matchTerminalToken('test-token')).toBeNull()
  })

  it('accepts demo kiosk tokens only with HEIMDALL_ENABLE_DEV=true', () => {
    prodLike()
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    expect(matchTerminalToken('kiosk-token-op10')?.method).toBe('dev-token')
  })

  it('accepts configured workstation tokens (min 16 chars) bound to a workstation and its stations', () => {
    prodLike()
    process.env.HEIMDALL_TERMINAL_TOKENS = 'short@pc-1:OP10, ws-op10-7f3e9c2a1b4d5e6f@pc-op10:STATION-OP10-01|GUID-OP10 '
    expect(matchTerminalToken('ws-op10-7f3e9c2a1b4d5e6f')).toMatchObject({
      method: 'workstation-token', clientPcId: 'pc-op10', allowedStations: ['station-op10-01', 'guid-op10']
    })
    expect(matchTerminalToken('short')).toBeNull()
    expect(matchTerminalToken('ws-op10-7f3e9c2a1b4d5e6X')).toBeNull()
  })

  it('takes the token from the X-Terminal-Token header, not from the query string outside dev mode (review terminal-05)', async () => {
    prodLike()
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op10-7f3e9c2a1b4d5e6f@pc-op10:LINE-03-OP010'
    // A query token ends up in proxy access logs with every request line: refused outside dev mode.
    await expect(requireTerminalAuth(kioskEvent({}, '10.0.5.20', '/api/terminal/machine/LINE-03-OP010?token=ws-op10-7f3e9c2a1b4d5e6f')))
      .rejects.toMatchObject({ statusCode: 401 })
    expect(warn.mock.calls.flat().join(' ')).toContain('X-Terminal-Token')
    expect(warn.mock.calls.flat().join(' ')).not.toContain('ws-op10-7f3e9c2a1b4d5e6f')
    expect(await requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op10-7f3e9c2a1b4d5e6f' }))).toMatchObject({ method: 'workstation-token', clientPcId: 'pc-op10' })
    // Explicit dev mode still reads it (local tooling).
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    expect(await requireTerminalAuth(kioskEvent({}, '10.0.5.20', '/api/terminal/machine/LINE-03-OP010?token=ws-op10-7f3e9c2a1b4d5e6f'))).toMatchObject({ method: 'workstation-token' })
  })

  it('ignores unbound token entries (they used to open every station)', () => {
    prodLike()
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    for (const entry of ['unbound-token-0123456789', 'nostations-0123456789@pc-1:', 'noclient-01234567890@:OP10']) {
      process.env.HEIMDALL_TERMINAL_TOKENS = entry
      expect(parseTerminalTokenEntry(entry)).toBeNull()
      expect(matchTerminalToken(entry.split('@')[0])).toBeNull()
    }
    // The warning names only the token prefix, never the secret.
    expect(warn.mock.calls.flat().join(' ')).not.toContain('unbound-token-0123456789')
  })
})

describe('workstation tokens bound to a ClientPc only (stations from the backend)', () => {
  it('parses <token>@<clientPcId> and resolves the bound stations through workstation-identity with the service key', async () => {
    prodLike()
    process.env.BACKEND_API_URL = 'http://backend.test'
    process.env.HEIMDALL_BFF_SERVICE_KEY = 'svc-key-0123456789abcdef0123456789abcdef'
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op20-0123456789abcdef@pc-op20'
    expect(parseTerminalTokenEntry('ws-op20-0123456789abcdef@pc-op20')).toEqual({ token: 'ws-op20-0123456789abcdef', clientPcId: 'pc-op20', stations: [] })
    const fetchMock = vi.fn(async () => ({ valid: true, status: 'Valid', clientPcId: 'pc-op20', stationKeys: ['LINE1-OP20', '20202020-0000-4000-8000-000000000020'] }))
    ;(globalThis as any).$fetch = fetchMock
    const result = await requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))
    expect(result).toMatchObject({ method: 'workstation-token', clientPcId: 'pc-op20', allowedStations: ['line1-op20', '20202020-0000-4000-8000-000000000020'] })
    expect(fetchMock).toHaveBeenCalledWith('http://backend.test/api/v1/pki/workstation-identity', expect.objectContaining({
      // With the kiosk's socket address, so the backend can count it and not the BFF.
      method: 'POST', body: { clientPcId: 'pc-op20' }, headers: { 'X-Forwarded-For': '10.0.5.20', 'X-Heimdall-Service-Key': 'svc-key-0123456789abcdef0123456789abcdef' }
    }))
    expect(() => assertTerminalStationAccess(result, 'LINE1-OP20')).not.toThrow()
    expect(() => assertTerminalStationAccess(result, 'LINE1-OP30')).toThrow()
    // Cached: a second request does not ask the backend again.
    await requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('rejects a token whose ClientPc the backend does not know (401) and answers 503 while it is unreachable', async () => {
    prodLike()
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op20-0123456789abcdef@pc-gone'
    ;(globalThis as any).$fetch = vi.fn(async () => ({ valid: false, status: 'Unknown', reason: 'No registered client PC has this id.' }))
    await expect(requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 401 })
    clearWorkstationIdentityCache()
    ;(globalThis as any).$fetch = vi.fn(async () => { throw new Error('ECONNREFUSED') })
    await expect(requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 503 })
  })

  it('answers a refused service key or an unreadable ClientPc as a server configuration error, not as unavailable (review terminal-17)', async () => {
    prodLike()
    resetBffConfigurationErrorLog()
    const error = vi.spyOn(console, 'error').mockImplementation(() => {})
    vi.spyOn(console, 'warn').mockImplementation(() => {})
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op20-0123456789abcdef@IPC-OP20'
    const refuse = (status: number, data: Record<string, unknown>) => vi.fn(async () => { throw Object.assign(new Error(String(status)), { statusCode: status, response: { status }, data }) })

    ;(globalThis as any).$fetch = refuse(401, { code: 3001, codeName: 'InvalidCredentials', message: 'X-Heimdall-Service-Key is missing or wrong.' })
    await expect(requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 500, statusMessage: expect.stringContaining('configuration') })
    clearWorkstationIdentityCache()
    ;(globalThis as any).$fetch = refuse(503, { code: 3003, codeName: 'AccessDenied', message: 'HEIMDALL_BFF_SERVICE_KEY is not configured.' })
    await expect(requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 500 })
    clearWorkstationIdentityCache()
    ;(globalThis as any).$fetch = refuse(400, { title: 'One or more validation errors occurred.' })
    await expect(requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 500 })
    const logged = error.mock.calls.map(c => String(c[0]))
    expect(logged.some(m => m.includes('HEIMDALL_BFF_SERVICE_KEY'))).toBe(true)
    expect(logged.some(m => m.includes('HEIMDALL_TERMINAL_TOKENS'))).toBe(true)
    // An outage stays an outage.
    clearWorkstationIdentityCache()
    ;(globalThis as any).$fetch = refuse(502, {})
    await expect(requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op20-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 503 })
  })

  it('warns once about a token entry whose ClientPc is not a GUID, naming only the token prefix', () => {
    prodLike()
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    for (let i = 0; i < 3; i++) expect(parseTerminalTokenEntry('wsxx-0123456789abcdef@IPC-OP10:LINE1-OP10')).toMatchObject({ clientPcId: 'IPC-OP10' })
    const guidWarnings = warn.mock.calls.map(c => String(c[0])).filter(m => m.includes('is not a GUID'))
    expect(guidWarnings).toHaveLength(1)
    expect(guidWarnings[0]).not.toContain('wsxx-0123456789abcdef')
    parseTerminalTokenEntry('wsyy-0123456789abcdef@9c0f6a1e-1111-4a6b-8c7d-9e0f1a2b3c4d')
    expect(warn.mock.calls.map(c => String(c[0])).filter(m => m.includes('is not a GUID'))).toHaveLength(1)
  })

  it('keeps the station-pinned token form without asking the backend', async () => {
    prodLike()
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op10-7f3e9c2a1b4d5e6f@pc-op10:STATION-OP10-01'
    const fetchMock = vi.fn()
    ;(globalThis as any).$fetch = fetchMock
    const result = await requireTerminalAuth(kioskEvent({ 'x-terminal-token': 'ws-op10-7f3e9c2a1b4d5e6f' }))
    expect(result.allowedStations).toEqual(['station-op10-01'])
    expect(fetchMock).not.toHaveBeenCalled()
  })
})

describe('terminal sessions and the dev / demo bypass', () => {
  it('accepts a signed-in session, including a development SSO simulation session', async () => {
    prodLike()
    // resolveSessionUser is the resolution getAuthenticatedUser uses (Better-Auth; the SSO simulation issues real sessions).
    state.sessionUser = { id: 'usr-admin-primary', role: 'system_admin' }
    const result = await requireTerminalAuth(kioskEvent({ cookie: 'better-auth.session_token=simulated-token.signature' }))
    expect(result).toMatchObject({ method: 'session', principal: 'user:usr-admin-primary' })
  })

  it('answers 401 without credentials outside dev mode', async () => {
    prodLike()
    await expect(requireTerminalAuth(kioskEvent())).rejects.toMatchObject({ statusCode: 401 })
  })

  it('lets anonymous kiosks through with HEIMDALL_ENABLE_DEV=true', async () => {
    prodLike()
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    expect(isTerminalAuthBypassEnabled()).toBe(true)
    const result = await requireTerminalAuth(kioskEvent())
    expect(result.method).toBe('dev-bypass')
  })

  it('keeps the bypass off with HEIMDALL_TERMINAL_DEV_BYPASS=false while dev mode stays on', async () => {
    prodLike()
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    process.env.HEIMDALL_TERMINAL_DEV_BYPASS = 'false'
    expect(isTerminalAuthBypassEnabled()).toBe(false)
    expect(isExplicitDevMode()).toBe(true)
    await expect(requireTerminalAuth(kioskEvent())).rejects.toMatchObject({ statusCode: 401 })
  })

  it('never bypasses under NODE_ENV=production, whatever else is set', async () => {
    prodLike()
    process.env.HEIMDALL_ENABLE_DEV = 'true'
    process.env.NODE_ENV = 'production'
    expect(isTerminalAuthBypassEnabled()).toBe(false)
    await expect(requireTerminalAuth(kioskEvent())).rejects.toMatchObject({ statusCode: 401 })
  })

  it('is not enabled by Vitest itself', () => {
    prodLike()
    process.env.VITEST = 'true'
    expect(isTerminalAuthBypassEnabled()).toBe(false)
  })
})

describe('terminal production path: workstation certificate from the trusted reverse proxy', () => {
  const certHeader = () => ({ 'x-client-cert': encodeURIComponent(WORKSTATION_PEM + '\n') })

  function trustProxy() {
    prodLike()
    process.env.HEIMDALL_TRUST_CLIENT_CERT_HEADER = 'true'
    process.env.HEIMDALL_TRUSTED_PROXIES = '127.0.0.1, 10.0.5.0/24'
  }

  function backendAnswers(answer: any) {
    const fetchMock = vi.fn(async () => answer)
    ;(globalThis as any).$fetch = fetchMock
    return fetchMock
  }

  it('matches trusted proxies by exact address and IPv4 CIDR (IPv4-mapped IPv6 too)', () => {
    trustProxy()
    expect(isTrustedProxyAddress('127.0.0.1')).toBe(true)
    expect(isTrustedProxyAddress('::ffff:10.0.5.77')).toBe(true)
    expect(isTrustedProxyAddress('10.0.6.1')).toBe(false)
    expect(isTrustedProxyAddress(undefined)).toBe(false)
  })

  it('ignores malformed trusted-proxy entries instead of reading them as /0 (fail closed)', () => {
    trustProxy()
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    // "10.0.5.0/" used to parse as /0 and trust every IPv4 peer; "0x10" / "1e1" as /16 and /10.
    for (const entry of ['10.0.5.0/', '10.0.5.0/0x10', '10.0.5.0/1e1', '10.0.5.0/33', '10.0.5.0/ 24', 'proxy.plant.local']) {
      process.env.HEIMDALL_TRUSTED_PROXIES = entry
      expect(isTrustedProxyAddress('203.0.113.9'), entry).toBe(false)
      expect(isTrustedProxyAddress('10.0.5.7'), entry).toBe(false)
    }
    expect(warn.mock.calls.map(c => String(c[0])).filter(m => m.includes('HEIMDALL_TRUSTED_PROXIES') && m.includes('malformed'))).toHaveLength(6)
    // Well-formed entries next to a malformed one still work; exact IPv6 entries match in any spelling.
    process.env.HEIMDALL_TRUSTED_PROXIES = '10.0.5.0/, 10.0.5.0/24, 2001:DB8:0:0::1'
    expect(isTrustedProxyAddress('10.0.5.7')).toBe(true)
    expect(isTrustedProxyAddress('203.0.113.9')).toBe(false)
    expect(isTrustedProxyAddress('2001:db8::1')).toBe(true)
  })

  it('parses URL-encoded PEM, single-line PEM and bare base64 DER', () => {
    const encoded = parseForwardedCertificate(encodeURIComponent(WORKSTATION_PEM))
    expect(encoded?.x509.subject).toContain('IPC-L03-CONVEYOR-MAIN')
    expect(parseForwardedCertificate(WORKSTATION_PEM.replace(/\n/g, ' '))?.x509.fingerprint256).toBe(encoded?.x509.fingerprint256)
    const der = WORKSTATION_PEM.replace(/-----(BEGIN|END) CERTIFICATE-----/g, '').replace(/\s+/g, '')
    expect(parseForwardedCertificate(der)?.x509.fingerprint256).toBe(encoded?.x509.fingerprint256)
    expect(parseForwardedCertificate('not a certificate')).toBeNull()
  })

  it('ignores the header unless HEIMDALL_TRUST_CLIENT_CERT_HEADER=true', async () => {
    prodLike()
    process.env.HEIMDALL_TRUSTED_PROXIES = '10.0.5.0/24'
    const fetchMock = backendAnswers({ valid: true, clientPcId: 'pc-1', stationKeys: ['LINE-03-OP010'] })
    await expect(requireTerminalAuth(kioskEvent(certHeader()))).rejects.toMatchObject({ statusCode: 401 })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('ignores the header from a peer that is not a trusted proxy', async () => {
    trustProxy()
    const fetchMock = backendAnswers({ valid: true, clientPcId: 'pc-1', stationKeys: ['LINE-03-OP010'] })
    await expect(requireTerminalAuth(kioskEvent(certHeader(), '192.168.1.50'))).rejects.toMatchObject({ statusCode: 401 })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('accepts a certificate the backend validates and maps, scoped to the bound stations', async () => {
    trustProxy()
    const fetchMock = backendAnswers({ valid: true, status: 'Valid', clientPcId: 'pc-1', stationKeys: ['LINE-03-OP010', 'GUID-OP010'] })
    const auth = await requireTerminalAuth(kioskEvent(certHeader()))
    expect(auth).toMatchObject({ method: 'client-certificate', clientPcId: 'pc-1' })
    expect(fetchMock).toHaveBeenCalledWith(expect.stringContaining('/api/v1/pki/workstation-identity'),
      expect.objectContaining({ method: 'POST', body: { certificatePem: expect.stringContaining('BEGIN CERTIFICATE') } }))

    expect(() => assertTerminalStationAccess(auth, 'line-03-op010')).not.toThrow()
    expect(() => assertTerminalStationAccess(auth, 'unknown-id', 'GUID-OP010')).not.toThrow()
    expect(() => assertTerminalStationAccess(auth, 'LINE-09-OP900', null)).toThrow(expect.objectContaining({ statusCode: 403 }))

    // Cached per certificate fingerprint.
    await requireTerminalAuth(kioskEvent(certHeader()))
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('a certificate kiosk sees a refused service key as a configuration error, not as PKI unavailable (review terminal-17)', async () => {
    trustProxy()
    resetBffConfigurationErrorLog()
    vi.spyOn(console, 'error').mockImplementation(() => {})
    ;(globalThis as any).$fetch = vi.fn(async () => { throw Object.assign(new Error('401'), { statusCode: 401, response: { status: 401 }, data: { code: 3001, codeName: 'InvalidCredentials' } }) })
    await expect(requireTerminalAuth(kioskEvent(certHeader()))).rejects.toMatchObject({ statusCode: 500 })
  })

  it('rejects a certificate the backend does not validate (revoked, untrusted, unmapped)', async () => {
    trustProxy()
    backendAnswers({ valid: false, status: 'Revoked', reason: 'The certificate has been revoked in Heimdall.' })
    await expect(requireTerminalAuth(kioskEvent(certHeader()))).rejects.toMatchObject({ statusCode: 401, statusMessage: expect.stringContaining('Revoked') })
  })

  it('keeps the verified certificate for the backend to re-validate on ticket creation', async () => {
    trustProxy()
    backendAnswers({ valid: true, status: 'Valid', clientPcId: 'pc-1', stationKeys: ['LINE-03-OP010'] })
    const auth = await requireTerminalAuth(kioskEvent(certHeader()))
    expect(auth.certificatePem).toContain('-----BEGIN CERTIFICATE-----')
  })

  it('sends the BFF service key on the workstation-identity call when configured', async () => {
    trustProxy()
    process.env.HEIMDALL_BFF_SERVICE_KEY = 'svc-key-0123456789abcdef0123456789abcdef'
    const fetchMock = backendAnswers({ valid: true, status: 'Valid', clientPcId: 'pc-1', stationKeys: [] })
    await requireTerminalAuth(kioskEvent(certHeader()))
    expect(fetchMock).toHaveBeenCalledWith(expect.any(String), expect.objectContaining({
      headers: { 'X-Forwarded-For': '10.0.5.20', 'X-Heimdall-Service-Key': 'svc-key-0123456789abcdef0123456789abcdef' }
    }))
  })

  it('station-scopes workstation tokens like certificates, but not sessions', () => {
    expect(() => assertTerminalStationAccess({ method: 'session', principal: 'user:u1' }, 'ANY')).not.toThrow()
    const token = { method: 'workstation-token' as const, principal: 'workstation:ws-o…', clientPcId: 'pc-1', allowedStations: ['station-op10-01'] }
    expect(() => assertTerminalStationAccess(token, 'STATION-OP10-01')).not.toThrow()
    expect(() => assertTerminalStationAccess(token, 'ANY')).toThrow(expect.objectContaining({ statusCode: 403 }))
  })
})
