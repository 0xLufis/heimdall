import { afterEach, describe, expect, it } from 'vitest'
import { useAppI18n } from '~/composables/useAppI18n'
import { HEIMDALL_ROLES, roleLabel } from '~/utils/roles'
import { localizedRoleLabel } from '~/utils/roleDisplay'
import { escalationActorLabel, localizedStoredTargetLabel, localizedTargetLabel, targetLabel } from '~/utils/escalationMatrix'
import { assigneeName } from '~/utils/ticketAssignee'
import en from '~/locales/en/common.json'
import { mount } from '@vue/test-utils'
import PageState from '~/components/common/PageState.vue'
import { historyNoteText, historyValueText, ticketTimeline } from '~/utils/ticketHistory'
import { emptyListCopy, noMembershipMessage } from '~/utils/firstRun'
import { backendErrorMessage, fetchErrorMessage } from '~/utils/fetchError'
import { sharedRowReadOnlyReason } from '~/utils/tenantRows'

/**
 * Texts shared by several translated areas: role names and the escalation targets the server composes from a role
 * (docs/guide/TRANSLATION.md). Stored names (a group, a person, a label someone typed) stay as stored.
 */
afterEach(() => useAppI18n().setLocale('en'))

describe('role names follow the language', () => {
  it('every catalogue role has a translated name, and English matches the catalogue', () => {
    expect(Object.keys(en.roles).sort()).toEqual([...HEIMDALL_ROLES].sort())
    for (const role of HEIMDALL_ROLES) expect(localizedRoleLabel(role), role).toBe(roleLabel(role))
  })

  it('in Hungarian', () => {
    useAppI18n().setLocale('hu')
    expect(localizedRoleLabel('technician')).toBe('Karbantartó')
    expect(localizedRoleLabel('shift_leader')).toBe('Műszakvezető')
    expect(localizedRoleLabel('plant_director')).toBe('Üzemigazgató')
    expect(localizedRoleLabel(undefined)).toBe('Felhasználó')
    expect(localizedRoleLabel('custom_role')).toBe('custom_role')
    // The English catalogue name the BFF and policy texts use does not change.
    expect(roleLabel('technician')).toBe('Maintenance Technician')
  })
})

describe('escalation targets composed from a role follow the language', () => {
  it('a role target with its default English label shows the translated role', () => {
    useAppI18n().setLocale('hu')
    expect(localizedTargetLabel('Role', 'shift_leader', 'Shift leader')).toBe('Műszakvezető')
    expect(localizedTargetLabel('Role', 'plant_director', 'Plant director')).toBe('Üzemigazgató')
    expect(localizedTargetLabel('Role', 'manager', 'Manager')).toBe('Üzemvezető')
    expect(localizedTargetLabel('Role', 'manager', 'Role manager')).toBe('Üzemvezető')
    expect(localizedTargetLabel('Role', 'technician', '')).toBe('Karbantartó')
    expect(localizedTargetLabel('DedicatedEngineer', null, 'Responsible engineer (dedications)')).toBe('Felelős mérnök')
    // History entries carry no role code: the role is recognised from its default label.
    expect(localizedTargetLabel('Role', null, 'Plant director')).toBe('Üzemigazgató')
    expect(localizedStoredTargetLabel('Shift leader')).toBe('Műszakvezető')
    expect(targetLabel({ kind: 'Role', value: 'shift_leader', label: 'Shift leader' })).toBe('Műszakvezető')
    expect(targetLabel(null)).toBe('Nincs hozzárendelve')
  })

  it('a custom or stored name stays as stored', () => {
    useAppI18n().setLocale('hu')
    expect(localizedTargetLabel('Role', 'shift_leader', 'Night shift coordinators')).toBe('Night shift coordinators')
    expect(localizedTargetLabel('PersonnelGroup', 'g1', 'Process Engineering')).toBe('Process Engineering')
    expect(localizedTargetLabel('User', 'u1', 'Ada Ampere')).toBe('Ada Ampere')
    expect(localizedStoredTargetLabel('Ada Ampere')).toBe('Ada Ampere')
  })

  it('reads unchanged in English', () => {
    expect(localizedTargetLabel('Role', 'shift_leader', 'Shift leader')).toBe('Shift leader')
    expect(localizedTargetLabel('Role', 'shift_leader', '')).toBe('Shift Leader')
    expect(targetLabel({ kind: 'DedicatedEngineer', value: null, label: null })).toBe('Responsible engineer')
  })
})

describe('ticket history entries the backend writes as fixed sentences follow the language', () => {
  const ticket = (changeHistory: NonNullable<Parameters<typeof ticketTimeline>[0]['changeHistory']>) =>
    ticketTimeline({ createdAt: '2026-11-27T08:00:00Z', changeHistory })
  const titles = (entries: ReturnType<typeof ticketTimeline>) => entries.flatMap(e => (e.kind === 'event' ? [[e.title, e.detail]] : []))

  it('in Hungarian, and server free text stays as stored', () => {
    useAppI18n().setLocale('hu')
    expect(historyNoteText('status', 'Resolved with closing note')).toBe('Megoldva lezáró jegyzettel')
    expect(historyNoteText('closingNoteRootCause', 'Closing note amended')).toBe('Lezáró jegyzet kiegészítve')
    expect(historyNoteText('assignedTo', 'Handed over')).toBe('Átadva')
    expect(historyNoteText('status', 'Picked up via station QR code')).toBe('Picked up via station QR code')
    expect(historyValueText(true)).toBe('Igen')
    expect(historyValueText('not blocking')).toBe('nem akadályozza')
    const entries = titles(ticket([
      { id: 'a', timestamp: '2026-11-27T09:00:00Z', field: 'escalationAcknowledged', oldValue: null, newValue: 'L2', note: 'Escalation L2 acknowledged: work picked up' },
      { id: 'b', timestamp: '2026-11-27T10:00:00Z', field: 'isEscalated', oldValue: false, newValue: true, note: 'Escalated to dedicated engineer (parallel work)' }
    ]))
    expect(entries).toContainEqual(['L2 eszkaláció nyugtázva: munka elvállalva', null])
    expect(entries).toContainEqual(['Módosítva – eszkalálva: Nem → Igen', 'Escalated to dedicated engineer (parallel work)'])
  })
})

describe('shared page and empty-list states follow the language', () => {
  it('in Hungarian, with the noun the caller translated', () => {
    useAppI18n().setLocale('hu')
    expect(emptyListCopy({ noun: 'alkatrész', hasFilters: true, hasOrganization: true, nextStep: 'x' }).title).toBe('Nincs a szűrőknek megfelelő alkatrész.')
    expect(emptyListCopy({ noun: 'alkatrész', hasFilters: false, hasOrganization: true, nextStep: 'x' }).title).toBe('Még nincs alkatrész.')
    expect(noMembershipMessage()).toMatch(/^Még nem vagy tagja/)
  })

  it('PageState in Hungarian', () => {
    useAppI18n().setLocale('hu')
    const w = mount(PageState, { props: { kind: 'not-found', entity: 'beszállító', reference: 'S-1', backTo: '/x' }, global: { stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    expect(w.text()).toContain('Nem található ilyen beszállító')
    expect(w.text()).toContain('„S-1”')
    expect(w.text()).toContain('Vissza a listához')
  })
})

describe('backend error codes follow the language', () => {
  const failure = (status: number, data: Record<string, unknown>) => ({ statusCode: status, data })

  it('in Hungarian, by code, with the server message as fallback', () => {
    useAppI18n().setLocale('hu')
    expect(fetchErrorMessage(failure(400, { code: 2013, codeName: 'ClosingNoteRequired', message: 'Required field: Issue.' }), 'x'))
      .toBe('A hibajegy megoldásához lezáró jegyzet kell, benne a problémával és az azonnali intézkedéssel.')
    expect(fetchErrorMessage(failure(409, { code: 2013, codeName: 'ClosingNoteRequired', message: 'The ticket has no closing note yet; resolve it with one first.' }), 'x'))
      .toBe('A hibajegynek még nincs lezáró jegyzete: előbb oldd meg egy jegyzettel.')
    expect(backendErrorMessage({ code: 2012, codeName: 'TicketNotEscalated', message: 'The ticket has no active escalation.' }, 'x'))
      .toBe('A hibajegynek nincs nyugtázható aktív eszkalációja.')
    expect(fetchErrorMessage(failure(409, { code: 2004, codeName: 'TicketAlreadyClosed', message: 'The maintenance ticket is already closed.' }), 'x')).toBe('A hibajegy már le van zárva.')
    expect(fetchErrorMessage(failure(503, { code: 5004, codeName: 'ModuleDisabled', message: 'm', details: 'Inventory' }), 'x')).toMatch(/^A\(z\) Inventory modul ki van kapcsolva/)
    expect(fetchErrorMessage(failure(403, { code: 3017, codeName: 'CrossSiteRequestRejected', message: 'm' }), 'x')).toMatch(/^A szerver elutasította a kérést/)
    expect(fetchErrorMessage(failure(409, { code: 2006, codeName: 'TicketClosureBlocked', message: 'm', openTasks: [{ key: 'MAINT-7' }, { key: 'TASK-000012' }] }), 'x'))
      .toBe('Várakozás 2 kapcsolódó feladat elkészültére: MAINT-7, TASK-000012.')
    expect(fetchErrorMessage(failure(403, { code: 3003, codeName: 'AccessDenied', message: 'Global entries (without an organisation) are read-only for organisation users; only platform administrators change them.' }), 'x'))
      .toMatch(/^A közös \(szervezet nélküli\) bejegyzéseket/)
    // A specific server sentence under a shared code, and an unknown code, keep the server message.
    expect(fetchErrorMessage(failure(403, { code: 3003, codeName: 'AccessDenied', message: 'The station is not bound to the calling device.' }), 'x')).toBe('The station is not bound to the calling device.')
    expect(fetchErrorMessage(failure(400, { code: 1000, codeName: 'InvalidInput', message: 'Title is too long.' }), 'x')).toBe('Title is too long.')
    expect(sharedRowReadOnlyReason('part')).toMatch(/^Közös alkatrész \(nincs szervezete\)/)
  })

  it('English keeps the server sentence', () => {
    expect(fetchErrorMessage(failure(400, { code: 2013, codeName: 'ClosingNoteRequired', message: 'Required field: Issue.' }), 'x')).toBe('Required field: Issue.')
  })
})

describe('labels the server or the mappers compose from fixed words', () => {
  it('in Hungarian', () => {
    useAppI18n().setLocale('hu')
    expect(localizedTargetLabel('DedicatedEngineer', null, 'Responsible engineer: Ada Ampere (Demo)')).toBe('Felelős mérnök: Ada Ampere (Demo)')
    expect(localizedStoredTargetLabel('Responsible engineer (no station on the ticket)')).toBe('Felelős mérnök (a hibajegyen nincs állomás)')
    expect(localizedStoredTargetLabel('Responsible team: Laser crew')).toBe('Felelős csapat: Laser crew')
    expect(escalationActorLabel('System:EscalationMatrix')).toBe('automatikus, eszkalációs mátrix')
    expect(escalationActorLabel('Hugo Hertz (Demo)')).toBe('Hugo Hertz (Demo)')
  })

  it('the mappers\' "Unassigned" is no person', () => {
    expect(assigneeName('Unassigned')).toBe('')
    expect(assigneeName(' Ada Ampere ')).toBe('Ada Ampere')
    expect(assigneeName(null)).toBe('')
  })
})
