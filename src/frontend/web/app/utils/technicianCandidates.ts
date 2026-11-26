import { isKnownRole, roleLabel } from './roles'
import { enumLabel } from './enumLabels'

/**
 * One entry of `GET /api/v1/Technician/candidates` (`TechnicianCandidateDto`): the people a ticket, a dedication or
 * an absence may name. `department` and `specialization` exist on the DTO but the backend does not fill them yet,
 * so they are optional and shown only when present.
 */
export interface TechnicianCandidate {
  id?: string | null
  name?: string | null
  email?: string | null
  role?: string | null
  department?: string | null
  specialization?: string | null
  isOutOfOffice?: boolean | null
}

/** A picker row for a candidate (the shape of `SearchableTargetCombobox`'s `TargetItem`). */
export interface CandidatePickerItem {
  id: string
  label: string
  sublabel?: string
  badge?: string
  role?: string
  isOutOfOffice?: boolean
  raw: TechnicianCandidate
}

const filled = (value: unknown): value is string => typeof value === 'string' && value.trim() !== ''

/**
 * The second line of a candidate row: e-mail, department and specialization, whichever the server sent, joined with
 * " • ". Never "null" or an empty segment (the pickers used to print `${department} • ${specialization}` unchecked).
 */
export function candidateSublabel(c: TechnicianCandidate): string {
  return [c.email, c.department, c.specialization].filter(filled).map(v => v.trim()).join(' • ')
}

/**
 * A candidate as a picker row: the id is the user id, the label the name (the id when the account has no name),
 * the badge the role's label (`roleLabel`; `enumLabel` for a role this build does not know, never the stored identifier). Candidates without an id are dropped by
 * {@link candidatePickerItems}: a pick must name a user.
 */
export function candidatePickerItem(c: TechnicianCandidate): CandidatePickerItem | null {
  if (!filled(c.id)) return null
  const sublabel = candidateSublabel(c)
  return {
    id: c.id.trim(),
    label: filled(c.name) ? c.name.trim() : c.id.trim(),
    ...(sublabel ? { sublabel } : {}),
    ...(filled(c.role) ? { badge: isKnownRole(c.role.trim().toLowerCase()) ? roleLabel(c.role) : enumLabel(c.role), role: c.role } : {}),
    isOutOfOffice: !!c.isOutOfOffice,
    raw: c
  }
}

/** {@link candidatePickerItem} for a whole answer; anything that is not a list is no candidates. */
export function candidatePickerItems(list: unknown): CandidatePickerItem[] {
  if (!Array.isArray(list)) return []
  return list.map(c => candidatePickerItem((c ?? {}) as TechnicianCandidate)).filter((c): c is CandidatePickerItem => c !== null)
}
