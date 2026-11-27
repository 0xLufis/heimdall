import { afterEach, describe, expect, it } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { useAppI18n } from '~/composables/useAppI18n'
import {
  checkInDescription,
  checkInTitle,
  generatedKioskFaultCode,
  kioskDispatchDescription,
  kioskDispatchTitle,
  ticketDescriptionText,
  ticketTitleText
} from '~/utils/ticketGeneratedText'
import { terminalTicketDescription } from '../../../src/frontend/web/server/utils/terminalTickets'

/**
 * Ticket text the kiosk and the QR phone page generate is stored in English and shown in the reader's language;
 * anything else (edited, typed, written by a script) stays as stored (utils/ticketGeneratedText.ts).
 */
afterEach(() => useAppI18n().setLocale('en'))

const kioskTicket = (title: string, description = '', extra: Record<string, unknown> = {}) =>
  ({ title, description, originatorType: 'TerminalKiosk', ...extra })

describe('kiosk dispatch text', () => {
  it('stores the English preset text', () => {
    expect(kioskDispatchTitle('ERR-SAFETY-01')).toBe('[ERR-SAFETY-01] E-STOP / Safety Interlock')
    expect(kioskDispatchDescription('ERR-MECH-02')).toBe('Part jammed in pneumatic feeder track or indexing nest stalled.')
  })

  it('the kiosk page sends the stored text from the English messages, not its own copy', () => {
    const page = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/terminal/machine/[id].vue'), 'utf8')
    expect(page).toContain('title: kioskDispatchTitle(selectedPreset.value.code)')
    expect(page).toContain('description: kioskDispatchDescription(selectedPreset.value.code)')
    expect(page).not.toContain('E-STOP / Safety Interlock')
  })

  it('reads in English as stored', () => {
    const ticket = kioskTicket(kioskDispatchTitle('ERR-SAFETY-01'), kioskDispatchDescription('ERR-SAFETY-01'))
    expect(ticketTitleText(ticket)).toBe('[ERR-SAFETY-01] E-STOP / Safety Interlock')
    expect(ticketDescriptionText(ticket)).toBe(kioskDispatchDescription('ERR-SAFETY-01'))
  })

  it('reads in Hungarian, the operator note kept as typed', () => {
    useAppI18n().setLocale('hu')
    const stored = terminalTicketDescription(kioskDispatchDescription('ERR-THERM-03'), 'Hűtővíz szivárog')!
    const ticket = kioskTicket(kioskDispatchTitle('ERR-THERM-03'), stored)
    expect(ticketTitleText(ticket)).toBe('[ERR-THERM-03] Orsó-túlmelegedés / hűtési hiba')
    expect(ticketDescriptionText(ticket)).toBe(
      'Az orsó vagy a hajtás elérte a hőmérsékleti határt. Alacsony a hűtőkör nyomása.\n\nOperátor megjegyzése: Hűtővíz szivárog')
    const noteOnly = kioskTicket(kioskDispatchTitle('ERR-THERM-03'), terminalTicketDescription('', 'Csak megjegyzés')!)
    expect(ticketDescriptionText(noteOnly)).toBe('Operátor megjegyzése: Csak megjegyzés')
  })

  it('leaves edited, foreign and script-written text as stored', () => {
    useAppI18n().setLocale('hu')
    // Edited title, unknown code, another originator (a Lua script or the machine).
    expect(ticketTitleText(kioskTicket('[ERR-SAFETY-01] E-STOP pressed twice'))).toBe('[ERR-SAFETY-01] E-STOP pressed twice')
    expect(ticketTitleText(kioskTicket('[ERR-OTHER-99] Something'))).toBe('[ERR-OTHER-99] Something')
    const lua = { title: kioskDispatchTitle('ERR-SAFETY-01'), originatorType: 'MachineAutomatic' }
    expect(ticketTitleText(lua)).toBe(kioskDispatchTitle('ERR-SAFETY-01'))
    expect(generatedKioskFaultCode(lua)).toBeNull()
    // An edited description stays; so does a description of a ticket whose title was edited.
    expect(ticketDescriptionText(kioskTicket(kioskDispatchTitle('ERR-SAFETY-01'), 'Door 3 open'))).toBe('Door 3 open')
    expect(ticketDescriptionText(kioskTicket('Mine', kioskDispatchDescription('ERR-SAFETY-01')))).toBe(kioskDispatchDescription('ERR-SAFETY-01'))
  })

  it('the kiosk list (no originator) relies on the error code', () => {
    useAppI18n().setLocale('hu')
    const title = kioskDispatchTitle('ERR-COMM-05')
    expect(ticketTitleText({ title, errorCode: 'ERR-COMM-05' })).not.toBe(title)
    expect(ticketTitleText({ title, errorCode: 'ERR-MECH-02' })).toBe(title)
  })
})

describe('QR check-in text', () => {
  it('reads in Hungarian, the station and the name as stored', () => {
    useAppI18n().setLocale('hu')
    const ticket = { title: checkInTitle('NV-L2-OP060'), description: checkInDescription('Ada Ampere'), originatorType: 'ManualUser' }
    expect(ticketTitleText(ticket)).toBe('Karbantartó a helyszínen: NV-L2-OP060')
    expect(ticketDescriptionText(ticket)).toBe('Helyszíni QR-kódos bejelentkezés, igazolta: Ada Ampere.')
  })

  it('reads in English as stored, and other originators stay as stored', () => {
    const ticket = { title: checkInTitle('NV-L2-OP060'), description: checkInDescription('Ada Ampere') }
    expect(ticketTitleText(ticket)).toBe('Technician On-Site Check-In: NV-L2-OP060')
    expect(ticketDescriptionText(ticket)).toBe('Physical QR scan check-in verified by Ada Ampere.')
    useAppI18n().setLocale('hu')
    expect(ticketTitleText({ ...ticket, originatorType: 'MachineAutomatic' })).toBe(ticket.title)
    expect(ticketDescriptionText({ ...ticket, description: 'Typed by hand' })).toBe('Typed by hand')
  })
})
