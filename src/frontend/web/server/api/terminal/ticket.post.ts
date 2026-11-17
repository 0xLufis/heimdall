import { forwardedForHeaders } from '../../utils/forwardedFor'
import type { H3Event } from 'h3'
import { defineEventHandler, createError, getHeader } from 'h3'
import { isWebUiOrigin } from '../../utils/remoteDesktopGateway'
import { BODY_LIMITS, readLimitedBody } from '../../utils/requestBodyLimit'
import { rethrowBffConfigurationError } from '../../utils/bffConfigurationError'
import {
  requireTerminalAuth,
  resolveTerminalCredentials,
  assertTerminalStationAccess,
  boundTerminalStationKey,
  STATION_BOUND_METHODS
} from '../../utils/terminalAuth'
import {
  addTicketToStore,
  isGuid,
  mapBackendTicketToStore,
  toBackendTicketPayload,
  upsertTicketInStore,
  UNASSIGNED_ORGANIZATION,
  type MaintenanceTicket
} from '../../utils/ticketsStore'
import { fallbackOrganizationOf, ticketCallerFor } from '../../utils/ticketAccess'
import { machinesStore } from '../../utils/machinesStore'
import { bffServiceKeyHeaders } from '../../utils/backendProxy'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { optionalPositiveInt, terminalTicketDescription, workstationTicketRequest, type TerminalTicketFields } from '../../utils/terminalTickets'
import { fetchErrorStatus } from '../../../app/utils/fetchError'

/** Socket errors that mean the request never reached the backend (nothing can have been created). */
const NOT_SENT_CODES = new Set(['ECONNREFUSED', 'ENOTFOUND', 'EAI_AGAIN', 'ENETUNREACH', 'EHOSTUNREACH'])

/** The error codes and names along an error's `cause` chain (ofetch wraps the fetch error, which wraps the socket's). */
function causesOf(err: unknown): string[] {
  const found: string[] = []
  let e = err as { code?: unknown, name?: unknown, cause?: unknown } | null | undefined
  for (let depth = 0; e && typeof e === 'object' && depth < 4; depth++) {
    if (typeof e.code === 'string') found.push(e.code)
    if (typeof e.name === 'string') found.push(e.name)
    e = e.cause as typeof e
  }
  return found
}

/**
 * A repeat of a dispatch whose first request with the same Idempotency-Key is still being processed (the backend
 * waits up to 3 s for it, then answers 409 DuplicateEntity) or whose ticket has been deleted since: the dispatch
 * was sent before and may have created the ticket.
 */
const REPEATED_DISPATCH_MESSAGE = 'This dispatch was already sent and may have created a ticket. Check Active Dispatches before dispatching again.'

/**
 * Backend refusal → same status (400/401/403/404, 409 without an Idempotency-Key): the ticket was not created.
 * No answer at all is not a refusal: after a timeout, a reset connection or a 5xx the backend may well have
 * committed the ticket (it saves before it notifies), so the kiosk is told to check its list before dispatching
 * again (the retry carries the same Idempotency-Key). The same holds for the backend's 409 to a repeated key
 * ({@link REPEATED_DISPATCH_MESSAGE}). These answers carry `data.mayHaveBeenCreated`. Only a request that never
 * reached the backend (connection refused, host unknown) is "not created". Never a silent local ticket.
 */
function backendCreateError(err: any, idempotencyKey?: string): never {
  const status = Number(err?.response?.status || err?.statusCode || err?.status) || 0
  console.warn(`[terminal] backend ticket create failed: ${status || ''} ${err?.message || err}`)
  const code = err?.data?.codeName ?? err?.data?.code
  if (status === 409 && idempotencyKey && (code === undefined || code === 'DuplicateEntity' || code === 2005)) {
    throw createError({ statusCode: 409, statusMessage: REPEATED_DISPATCH_MESSAGE, data: { mayHaveBeenCreated: true } })
  }
  if (status >= 400 && status < 500) {
    throw createError({ statusCode: status, statusMessage: err?.data?.message || err?.data?.title || 'The backend rejected the terminal ticket.' })
  }
  const causes = causesOf(err)
  if (!status && causes.some(c => NOT_SENT_CODES.has(c))) {
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable; the ticket was not created.' })
  }
  const timedOut = !status && causes.some(c => c === 'TimeoutError' || c === 'AbortError' || c === 'ETIMEDOUT' || c === 'UND_ERR_HEADERS_TIMEOUT')
  throw createError({
    statusCode: timedOut ? 504 : 502,
    statusMessage: `The Heimdall backend ${timedOut ? 'did not answer in time' : 'did not confirm the ticket'}; it may have been created. Check the station's ticket list before dispatching again.`,
    data: { mayHaveBeenCreated: true }
  })
}

/**
 * The kiosk's `Idempotency-Key` (one per dispatch, the same on its retries), passed on so the backend
 * creates one ticket however often the dispatch is sent. 1 to 128 printable ASCII characters, as the
 * backend accepts; anything else is refused here (400). Undefined when the kiosk sent none.
 */
function idempotencyKeyOf(event: H3Event): string | undefined {
  const key = getHeader(event, 'idempotency-key')
  if (key === undefined) return undefined
  if (!/^[\x20-\x7E]{1,128}$/.test(key)) {
    throw createError({ statusCode: 400, statusMessage: 'Idempotency-Key must be 1 to 128 printable ASCII characters.' })
  }
  return key
}

/**
 * Only the kiosk page of this site may raise tickets. The client certificate is an ambient credential
 * (the browser presents it to any request for the host), so a page on another site could otherwise
 * auto-submit a form here and raise tickets, line stops included, as the workstation:
 *  - the body must be JSON (an HTML form can send only urlencoded, multipart or text/plain, and a
 *    cross-site `fetch` with a JSON body needs a CORS preflight the BFF does not grant);
 *  - a browser's `Sec-Fetch-Site` must say same-origin (or `none`: typed or bookmarked), and without
 *    it the `Origin`, when sent, must be the web UI's own. A request with neither comes from no browser.
 */
function assertKioskTicketRequest(event: H3Event) {
  const contentType = String(getHeader(event, 'content-type') || '').split(';')[0]!.trim().toLowerCase()
  if (contentType !== 'application/json') {
    throw createError({ statusCode: 415, statusMessage: 'Kiosk tickets are sent as application/json.' })
  }
  const site = String(getHeader(event, 'sec-fetch-site') || '').trim().toLowerCase()
  const crossSite = site
    ? site !== 'same-origin' && site !== 'none'
    : !!getHeader(event, 'origin') && !isWebUiOrigin(event.headers)
  if (crossSite) {
    throw createError({ statusCode: 403, statusMessage: 'Kiosk tickets are accepted only from the kiosk page of this site.' })
  }
}

/** The ticket request: a JSON object (the route accepts no other content type). */
function parseTicketBody(raw: Buffer | undefined): Record<string, unknown> {
  let parsed: unknown
  try {
    parsed = raw && raw.length > 0 ? JSON.parse(raw.toString('utf8')) : undefined
  } catch {
    throw createError({ statusCode: 400, statusMessage: 'The ticket request is not valid JSON.' })
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
    throw createError({ statusCode: 400, statusMessage: 'Payload is required.' })
  }
  return parsed as Record<string, unknown>
}

/**
 * The backend machine id (GUID) an operator-session kiosk's ticket is linked to: the id the page sent,
 * else the key resolved by the backend for the operator (`GET /api/v1/machine/{key}`, which also takes
 * custom identifiers). 400 when it cannot be resolved: a ticket without a station is neither listed on
 * the kiosk nor routed or counted by station, so it is not created at all.
 */
async function sessionStationId(headers: Record<string, string>, keys: string[], devMachineId?: string): Promise<string> {
  const known = keys.find(k => isGuid(k)) ?? (isGuid(devMachineId) ? devMachineId : undefined)
  if (known) return known
  const key = keys[0]!
  try {
    const found = await $fetch<{ id?: unknown, Id?: unknown } | null>(`${backendBaseUrl()}/api/v1/machine/${encodeURIComponent(key)}`, { headers, retry: 0, timeout: 8000 })
    const id = found?.id ?? found?.Id
    if (isGuid(id)) return id
  } catch (err) {
    const status = fetchErrorStatus(err)
    if (status === 401 || status === 403) throw createError({ statusCode: status, statusMessage: 'The backend refused the station lookup for this operator.' })
    if (status !== 404 && status !== 400) {
      console.warn(`[terminal] station lookup for a kiosk ticket failed: ${status ?? ''} ${(err as Error)?.message ?? err}`)
      throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable; the ticket was not created.' })
    }
  }
  throw createError({ statusCode: 400, statusMessage: `Station "${key}" is not known to the backend; the ticket was not created.` })
}

/**
 * Kiosk 2-click issue report. The backend is the only store:
 *  - workstation kiosks (certificate / bound token) → `POST /api/v1/terminal/tickets` with the BFF
 *    service key; the backend checks the station is bound to that workstation;
 *  - an operator session → `POST /api/v1/tickets` as the operator (backend tenant rules);
 *  - dev token / dev bypass only → a BFF-local demo ticket (no workstation identity to send).
 */
export default defineEventHandler(async (event) => {
  assertKioskTicketRequest(event)
  const idempotencyKey = idempotencyKeyOf(event)
  const idempotencyHeaders: Record<string, string> = idempotencyKey ? { 'Idempotency-Key': idempotencyKey } : {}
  // The route needs no session, so it authenticates from the headers, the session or the certificate
  // before it reads the body, and reads the body only up to 16 kB (413 above; before, h3 buffered any
  // size of body from anyone). A token in the body (older kiosk pages) is still accepted afterwards.
  const fromHeaders = await resolveTerminalCredentials(event)
  const body = parseTicketBody(await readLimitedBody(event, BODY_LIMITS.terminalTicket))
  const terminalAuth = fromHeaders ?? await requireTerminalAuth(event, typeof body.token === 'string' ? body.token : undefined)

  const stationId = String(body.stationId || body.machineId || '').trim()
  if (!stationId) {
    throw createError({ statusCode: 400, statusMessage: 'Station identifier is required.' })
  }
  // The key the kiosk was opened with (id or custom identifier); the page sends the station's id as `stationId`.
  const stationKey = typeof body.stationKey === 'string' && body.stationKey.trim() ? body.stationKey.trim() : stationId

  // A station of the BFF's demo fleet (explicit dev mode only; empty in production, machinesStore.ts).
  const machine = machinesStore.getMachineById(stationId) ?? machinesStore.getMachineById(stationKey)
  assertTerminalStationAccess(terminalAuth, stationId, stationKey, machine?.id, machine?.customIdentifier)
  const stationName = machine?.displayName || machine?.name || stationKey

  const category = String(body.category || 'Mechanical')
  const errorCode = String(body.errorCode || body.faultCode || 'ERR-GENERAL')
  // The operator's explicit choice wins ("Line Stop: NO" on a Critical preset stays no). Only a request
  // that does not say (an older client) gets the old default: a Critical ticket is a line stop.
  const isLineStop = body.isLineStop === undefined || body.isLineStop === null
    ? body.priority === 'Critical'
    : body.isLineStop === true
  const priority = String(body.priority || (errorCode.includes('SAFETY') || isLineStop ? 'Critical' : 'High'))
  const title = String(body.title || `[${errorCode}] ${category} Issue reported from Terminal`)
  // The preset's text and the operator's note: the note used to lose to the preset, which the kiosk always sends.
  const description = terminalTicketDescription(body.description, body.operatorNote) ?? `Station terminal 2-click issue submission for ${errorCode} at ${stationName}.`
  const fields: TerminalTicketFields = {
    stationId,
    title,
    description,
    category,
    errorCode,
    priority,
    isLineStop,
    operatorName: typeof body.operatorName === 'string' ? body.operatorName : undefined,
    // Optional: the backend resolves the code to the versioned error definition (legacy kiosks send errorCode only).
    errorNumber: optionalPositiveInt(body.errorNumber),
    catalogVersion: optionalPositiveInt(body.catalogVersion),
    errorVersion: optionalPositiveInt(body.errorVersion)
  }

  let ticket: MaintenanceTicket
  if (STATION_BOUND_METHODS.has(terminalAuth.method)) {
    let created: any
    try {
      created = await $fetch<any>(`${backendBaseUrl()}/api/v1/terminal/tickets`, {
        method: 'POST',
        headers: { ...forwardedForHeaders(event), ...bffServiceKeyHeaders(), ...idempotencyHeaders },
        // The backend resolves the key (id or custom identifier) and checks the binding itself; it gets
        // the key that passed the workstation's own check above, never another one from the request.
        body: workstationTicketRequest(terminalAuth, { ...fields, stationId: boundTerminalStationKey(terminalAuth, stationId, stationKey) ?? stationId }),
        timeout: 10000
      })
    } catch (err) {
      // A refused service key is the BFF's configuration (500, logged), not the kiosk's credentials.
      rethrowBffConfigurationError(err, 'kiosk ticket creation')
      backendCreateError(err, idempotencyKey)
    }
    if (!created?.id && !created?.Id) backendCreateError({ statusCode: 502 })
    // Cached in the station's organisation so the kiosk's ticket list shows it at once.
    const mapped = mapBackendTicketToStore(created)
    ticket = upsertTicketInStore({ ...mapped, stationName, category, errorCode }, machine?.organizationId ?? UNASSIGNED_ORGANIZATION)
  } else if (terminalAuth.method === 'session') {
    const caller = await ticketCallerFor(event)
    const requested: Partial<MaintenanceTicket> = {
      stationId: await sessionStationId(caller.headers, [stationId, stationKey], machine?.id),
      stationName,
      controllerId: machine?.controllers?.[0]?.id,
      title,
      description,
      status: 'Open',
      priority: priority as MaintenanceTicket['priority'],
      category,
      issueType: 'Maintenance',
      // Raised by the signed-in operator; the `TerminalKiosk` tag keeps the channel visible.
      originatorType: 'ManualUser',
      isLineStop,
      errorCode,
      alarmCode: errorCode,
      reportedErrorNumber: fields.errorNumber ?? null,
      reportedCatalogRevision: fields.catalogVersion ?? null,
      errorGroup: category,
      tags: ['TerminalKiosk', errorCode, category],
      externalOperatorName: fields.operatorName
    }
    let created: any
    try {
      created = await $fetch<any>(`${backendBaseUrl()}/api/v1/tickets`, {
        method: 'POST',
        headers: { ...caller.headers, ...idempotencyHeaders },
        body: toBackendTicketPayload(requested),
        timeout: 10000
      })
    } catch (err) {
      backendCreateError(err, idempotencyKey)
    }
    if (!created?.id && !created?.Id) backendCreateError({ statusCode: 502 })
    ticket = upsertTicketInStore({ ...mapBackendTicketToStore(created), stationName, category, errorCode }, fallbackOrganizationOf(caller))
  } else {
    // Dev token / dev bypass (never in production): a BFF-local demo ticket.
    const now = new Date()
    const suffix = Math.floor(1000 + Math.random() * 9000)
    ticket = addTicketToStore({
      id: `tkt-${now.getTime()}-${suffix}`,
      organizationId: machine?.organizationId ?? UNASSIGNED_ORGANIZATION,
      ticketNumber: `TKT-${now.toISOString().slice(0, 10).replace(/-/g, '')}-${suffix}`,
      stationId: machine?.id || stationId,
      stationName,
      machineType: machine?.machineType,
      groupId: machine?.groupId,
      controllerId: machine?.controllers?.[0]?.id,
      title,
      description,
      status: 'Open',
      priority,
      category,
      issueType: 'Maintenance',
      originatorType: 'ManualUser',
      isLineStop,
      lineStopDurationMinutes: isLineStop ? 0 : undefined,
      responsibleDepartment: machine?.responsibleTeams?.[0]?.name || 'Maintenance',
      errorCode,
      errorGroup: category,
      tags: ['TerminalKiosk', errorCode, category],
      reportedByUserId: 'terminal-workstation-kiosk',
      reportedByUserName: `Terminal @ ${stationName}`,
      createdAt: now.toISOString(),
      updatedAt: now.toISOString(),
      comments: [],
      attachments: [],
      changeHistory: []
    } as unknown as MaintenanceTicket & { organizationId: string })
  }

  return {
    success: true,
    ticketId: ticket.id,
    ticketNumber: ticket.ticketNumber,
    stationName,
    errorCode,
    category,
    priority: ticket.priority || priority,
    title: ticket.title || title,
    dispatchedAt: ticket.createdAt || new Date().toISOString(),
    message: `Maintenance ticket ${ticket.ticketNumber} successfully dispatched to floor technicians.`
  }
})
