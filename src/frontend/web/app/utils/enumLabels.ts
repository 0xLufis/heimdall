/**
 * Display labels for backend enum values that reach the UI as PascalCase identifiers ("InProgress",
 * "BusinessUnit", "CncMachining", "UiExtension"). One place for the rule, so no page prints the raw
 * name or invents its own spelling:
 *
 * - an enum that has a label map of its own keeps it, and the map lives next to the enum's other
 *   rules (ticket status `utils/stationStatus.ts`, task status `utils/taskTracking.ts`, escalation
 *   handover `utils/escalationMatrix.ts`, roles `shared/roles.ts`);
 * - every other value goes through {@link enumLabel}: words split at case changes, sentence case,
 *   known acronyms kept upper case ("CNC machining", "UI extension", "PLC").
 *
 * A value that is not an identifier (it has spaces or punctuation, or is already a label) is
 * returned unchanged apart from trimming, so user-entered names pass through untouched.
 */

/** Words kept upper case wherever they appear in an identifier. */
const ACRONYMS = new Set([
  'AD', 'AOI', 'API', 'CAD', 'CNC', 'CPU', 'CSV', 'DXF', 'EOL', 'HMI', 'HTTP', 'ID', 'IO', 'IP', 'IPC', 'IT', 'JSON', 'KPI', 'LDAP',
  'MES', 'MFA', 'OOO', 'OPC', 'OT', 'OU', 'PC', 'PKI', 'PLC', 'QR', 'RFID', 'SCADA', 'SLA', 'SMT', 'SQL', 'SSO', 'UA', 'UI',
  'URL', 'USB', 'VNC', 'VPN'
])

/** Identifiers whose word split alone does not give the product's wording. `ETC` is the catch-all ticket category. */
const OVERRIDES: Record<string, string> = {
  Etc: 'Other',
  ETC: 'Other'
}

const IDENTIFIER = /^[A-Za-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)*$/

/**
 * "In progress" for `InProgress`, "Business unit" for `BusinessUnit`, "CNC machining" for
 * `CncMachining`, "UI extension" for `UiExtension`, "Office hours" for `OfficeHours` and
 * `office_hours`; `empty` (an em dash) without a value. Non-identifiers come back as given (trimmed).
 */
export function enumLabel(value: unknown, empty = '—'): string {
  const raw = typeof value === 'string' ? value.trim() : typeof value === 'number' ? String(value) : ''
  if (!raw) return empty
  if (OVERRIDES[raw]) return OVERRIDES[raw]
  if (!IDENTIFIER.test(raw)) return raw
  const words = raw
    .split('_')
    .flatMap(part => part.match(/[A-Z]{2,}(?=[A-Z][a-z]|\d|$)|[A-Z]?[a-z]+|[A-Z]+|\d+/g) ?? [])
  if (words.length === 0) return raw
  return words
    .map((word, index) => {
      const upper = word.toUpperCase()
      if (ACRONYMS.has(upper)) return upper
      const lower = word.toLowerCase()
      return index === 0 ? lower.charAt(0).toUpperCase() + lower.slice(1) : lower
    })
    .join(' ')
}
