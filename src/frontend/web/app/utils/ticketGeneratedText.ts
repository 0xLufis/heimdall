/**
 * Ticket text the app itself generates, shown in the reader's language.
 *
 * Two screens create tickets with fixed text: the station terminal (kiosk) dispatch (title `[ERR-…] <fault label>`,
 * the fault's description, and the operator's typed note after `Operator note: `) and the QR phone page's station
 * check-in ("Technician On-Site Check-In: <station>", "Physical QR scan check-in verified by <name>."). The stored
 * text stays English on purpose: one plant's tickets read the same in reports, searches and Lua scripts whatever
 * language the operator's screen had. The UI recognises the generated text when it is exactly what the app wrote and
 * shows it in the current language; any other text (edited later, typed by a person, written by a Lua script or
 * the machine) is shown as stored. Existing tickets are covered too: nothing is rewritten.
 *
 * The English text the kiosk sends comes from `app/locales/en/kiosk.json` (`kioskDispatchTitle`,
 * `kioskDispatchDescription`), so what is stored and what is recognised cannot drift apart.
 */

import { en } from '~/locales'
import { currentAppLocale, translate, type MessageKey } from '~/composables/useAppI18n'

/** The fields this module reads; ticket views of the list, the kiosk and the BFF all have them. */
export interface GeneratedTextTicket {
  title?: string | null
  description?: string | null
  /** Absent on the kiosk's own ticket view; there the error code stands in for it. */
  originatorType?: string | null
  errorCode?: string | null
}

type FaultTexts = { label: string, description: string }

const englishFaults = en.kiosk.faults as unknown as Record<string, FaultTexts | Record<string, string>>

/** The English label and description of a kiosk fault preset, by its code (`ERR-SAFETY-01`). */
function englishFault(code: string): FaultTexts | undefined {
  if (code === 'category') return undefined
  const entry = englishFaults[code]
  return entry && typeof (entry as FaultTexts).label === 'string' ? entry as FaultTexts : undefined
}

const tr = (key: MessageKey, params?: Record<string, string | number>) => translate(currentAppLocale(), key, params)

/** The title a kiosk dispatch stores (English). */
export function kioskDispatchTitle(code: string): string {
  return `[${code}] ${englishFault(code)?.label ?? code}`
}

/** The description a kiosk dispatch stores for a preset (English; the BFF appends the operator's note). */
export function kioskDispatchDescription(code: string): string {
  return englishFault(code)?.description ?? ''
}

/** The prefix the BFF puts before the operator's typed note (`server/utils/terminalTickets.ts`). */
export const OPERATOR_NOTE_PREFIX = 'Operator note: '

export const CHECK_IN_TITLE_PREFIX = 'Technician On-Site Check-In: '
const CHECK_IN_DESCRIPTION = /^Physical QR scan check-in verified by (.+)\.$/s

/** The QR phone page's station check-in title (English, stored). */
export function checkInTitle(station: string): string {
  return `${CHECK_IN_TITLE_PREFIX}${station}`
}

/** The QR phone page's station check-in description (English, stored). */
export function checkInDescription(name: string): string {
  return `Physical QR scan check-in verified by ${name}.`
}

const KIOSK_TITLE = /^\[([A-Z0-9-]+)\] (.+)$/s

/** A kiosk ticket, or a view that does not say (the kiosk's own list, which carries the error code instead). */
function mayBeKioskTicket(ticket: GeneratedTextTicket, code: string): boolean {
  if (ticket.originatorType) return ticket.originatorType === 'TerminalKiosk'
  return !ticket.errorCode || ticket.errorCode === code
}

/** A ticket a person created (the check-in comes from the QR phone page, as the signed-in technician). */
function mayBeCheckIn(ticket: GeneratedTextTicket): boolean {
  return !ticket.originatorType || ticket.originatorType === 'ManualUser'
}

/** The kiosk fault code of a ticket whose title is exactly the one a kiosk dispatch generated, else null. */
export function generatedKioskFaultCode(ticket: GeneratedTextTicket): string | null {
  const match = KIOSK_TITLE.exec(ticket.title ?? '')
  if (!match) return null
  const code = match[1]!
  const fault = englishFault(code)
  if (!fault || match[2] !== fault.label || !mayBeKioskTicket(ticket, code)) return null
  return code
}

/** The ticket's title in the current language when the app generated it, else the stored title. */
export function ticketTitleText(ticket: GeneratedTextTicket | null | undefined): string {
  const title = ticket?.title ?? ''
  if (!ticket || !title) return title
  const code = generatedKioskFaultCode(ticket)
  if (code) return `[${code}] ${tr(`kiosk.faults.${code}.label` as MessageKey)}`
  if (title.startsWith(CHECK_IN_TITLE_PREFIX) && mayBeCheckIn(ticket)) {
    const station = title.slice(CHECK_IN_TITLE_PREFIX.length)
    if (station) return tr('tickets.generated.checkInTitle', { station })
  }
  return title
}

/** The ticket's description in the current language where the app generated it; the operator's own words stay. */
export function ticketDescriptionText(ticket: GeneratedTextTicket | null | undefined): string {
  const description = ticket?.description ?? ''
  if (!ticket || !description) return description
  const code = generatedKioskFaultCode(ticket)
  if (code) {
    const preset = kioskDispatchDescription(code)
    const note = (text: string) => tr('tickets.generated.operatorNote', { note: text })
    if (description === preset) return tr(`kiosk.faults.${code}.description` as MessageKey)
    const withNote = `${preset}\n\n${OPERATOR_NOTE_PREFIX}`
    if (description.startsWith(withNote)) return `${tr(`kiosk.faults.${code}.description` as MessageKey)}\n\n${note(description.slice(withNote.length))}`
    if (description.startsWith(OPERATOR_NOTE_PREFIX)) return note(description.slice(OPERATOR_NOTE_PREFIX.length))
    return description
  }
  if (mayBeCheckIn(ticket) && (ticket.title ?? '').startsWith(CHECK_IN_TITLE_PREFIX)) {
    const match = CHECK_IN_DESCRIPTION.exec(description)
    if (match) return tr('tickets.generated.checkInDescription', { name: match[1]! })
  }
  return description
}
