/**
 * The app's messages: one directory per language, one JSON file per area (`common`, `nav`, `tickets`, `inventory`,
 * `kiosk`, ...). A file's name is the first segment of its keys (`tickets.json` holds `tickets.*`). English is the
 * source language: every key exists there, and `LocaleSync.test.ts` fails when another language misses a key, has one
 * English does not, or repeats the English text without being listed as intentionally the same.
 *
 * A new area: add `<area>.json` to every language directory and to both objects below. A new language: see
 * `docs/guide/TRANSLATION.md`.
 */
import enCommon from './en/common.json'
import enNav from './en/nav.json'
import enTickets from './en/tickets.json'
import enInventory from './en/inventory.json'
import enKiosk from './en/kiosk.json'
import enDashboard from './en/dashboard.json'
import enEscalations from './en/escalations.json'
import enTasks from './en/tasks.json'
import enAuth from './en/auth.json'
import enMachines from './en/machines.json'
import enTelemetry from './en/telemetry.json'
import enPeople from './en/people.json'
import enSettings from './en/settings.json'
import enHelp from './en/help.json'
import enGroups from './en/groups.json'
import enMap from './en/map.json'
import enClients from './en/clients.json'
import huCommon from './hu/common.json'
import huNav from './hu/nav.json'
import huTickets from './hu/tickets.json'
import huInventory from './hu/inventory.json'
import huKiosk from './hu/kiosk.json'
import huDashboard from './hu/dashboard.json'
import huEscalations from './hu/escalations.json'
import huTasks from './hu/tasks.json'
import huAuth from './hu/auth.json'
import huMachines from './hu/machines.json'
import huTelemetry from './hu/telemetry.json'
import huPeople from './hu/people.json'
import huSettings from './hu/settings.json'
import huHelp from './hu/help.json'
import huGroups from './hu/groups.json'
import huMap from './hu/map.json'
import huClients from './hu/clients.json'

export const en = {
  common: enCommon,
  nav: enNav,
  tickets: enTickets,
  inventory: enInventory,
  kiosk: enKiosk,
  dashboard: enDashboard,
  escalations: enEscalations,
  tasks: enTasks,
  auth: enAuth,
  machines: enMachines,
  telemetry: enTelemetry,
  people: enPeople,
  settings: enSettings,
  help: enHelp,
  groups: enGroups,
  map: enMap,
  clients: enClients
}

export type Messages = typeof en

/** A message tree of another language: the same shape as English, leaves are text or plural forms. */
export type MessageTree = { [key: string]: string | PluralForms | MessageTree }

/** Plural forms of a counted message, chosen with `Intl.PluralRules` (`other` is required). */
export interface PluralForms { zero?: string; one?: string; two?: string; few?: string; many?: string; other: string }

export const hu: MessageTree = {
  common: huCommon,
  nav: huNav,
  tickets: huTickets,
  inventory: huInventory,
  kiosk: huKiosk,
  dashboard: huDashboard,
  escalations: huEscalations,
  tasks: huTasks,
  auth: huAuth,
  machines: huMachines,
  telemetry: huTelemetry,
  people: huPeople,
  settings: huSettings,
  help: huHelp,
  groups: huGroups,
  map: huMap,
  clients: huClients
}

/** Every key of the English messages, `area.group.name`; a plural message is one key (its forms are not). */
type Leaves<T, P extends string = ''> = {
  [K in keyof T & string]: T[K] extends string
    ? `${P}${K}`
    : T[K] extends { other: string }
      ? `${P}${K}`
      : Leaves<T[K], `${P}${K}.`>
}[keyof T & string]

export type MessageKey = Leaves<Messages>
