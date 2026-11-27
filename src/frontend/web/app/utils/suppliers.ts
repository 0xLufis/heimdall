/**
 * Suppliers of the parts catalogue (backend `PartsCatalogueController`, `/api/v1/parts-catalogue/suppliers`; BFF
 * `GET / POST /api/inventory/suppliers`, `PUT / DELETE /api/inventory/suppliers/{id}`). Reading: every signed-in
 * user, the own organisation's suppliers plus the shared ones (no organisation). Writing: ComponentManagement; shared
 * suppliers only by platform-wide roles (the backend answers 403 to everyone else).
 */
import type { Supplier } from '~/types/inventory'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/** Validation messages in the app's current language (`inventory.suppliers.validation`). */
const problem = (key: string, params?: Record<string, string | number>) => translate(currentAppLocale(), `inventory.suppliers.validation.${key}`, params)

/** A supplier as the API answers it (the response adds the owner and timestamps). */
export interface SupplierRow extends Supplier {
  /** Null: shared with every organisation. */
  organizationId?: string | null
  createdAt?: string | null
  updatedAt?: string | null
}

export const isSharedSupplier = (s: Pick<SupplierRow, 'organizationId'>): boolean => !s.organizationId

/** Who may change a supplier: ComponentManagement, and for a shared one a platform-wide role as well. */
export function mayEditSupplier(s: Pick<SupplierRow, 'organizationId'>, access: { canManageComponents: boolean; canAccessEveryOrganization: boolean }): boolean {
  return access.canManageComponents && (!isSharedSupplier(s) || access.canAccessEveryOrganization)
}

/** Matches name, contact, e-mail, phone, website, address and notes, case-insensitively. */
export function filterSuppliers<T extends Supplier>(rows: readonly T[], query: string): T[] {
  const q = query.trim().toLowerCase()
  if (!q) return [...rows]
  return rows.filter(s => [s.name, s.contactPerson, s.email, s.phoneNumber, s.website, s.address, s.notes, s.id]
    .some(v => typeof v === 'string' && v.toLowerCase().includes(q)))
}

/** The form's fields, all text (lead time as typed; a number input may hand over a number). */
export interface SupplierForm {
  name: string
  contactPerson: string
  email: string
  phoneNumber: string
  website: string
  leadTimeDays: string | number
  address: string
  notes: string
}

export const emptySupplierForm = (): SupplierForm => ({ name: '', contactPerson: '', email: '', phoneNumber: '', website: '', leadTimeDays: '', address: '', notes: '' })

export const supplierToForm = (s: Supplier): SupplierForm => ({
  name: s.name ?? '',
  contactPerson: s.contactPerson ?? '',
  email: s.email ?? '',
  phoneNumber: s.phoneNumber ?? '',
  website: s.website ?? '',
  leadTimeDays: typeof s.leadTimeDays === 'number' ? String(s.leadTimeDays) : '',
  address: s.address ?? '',
  notes: s.notes ?? ''
})

/** Field lengths the backend accepts (`InventorySupplierDto.Validate`). */
const MAX: Record<keyof SupplierForm, number> = { name: 255, contactPerson: 255, email: 255, phoneNumber: 64, website: 500, leadTimeDays: 4, address: 500, notes: 2000 }

/**
 * The request body (a full replacement: empty fields are sent as null, so clearing a field clears it) or the
 * problems, checked as the backend does.
 */
export function supplierBody(form: SupplierForm): { body: Omit<Supplier, 'id'> & Record<string, unknown> } | { problems: string[] } {
  const problems: string[] = []
  const text = (key: keyof SupplierForm): string | null => {
    const v = String(form[key] ?? '').trim()
    if (v.length > MAX[key]) problems.push(problem('tooLong', { field: key, max: MAX[key] }))
    return v || null
  }
  const name = text('name')
  if (!name) problems.push(problem('nameRequired'))
  const email = text('email')
  if (email && !/^[^\s@]+@[^\s@]+$/.test(email)) problems.push(problem('emailInvalid'))
  const lead = String(form.leadTimeDays ?? '').trim()
  let leadTimeDays: number | null = null
  if (lead) {
    const n = Number(lead)
    if (!Number.isInteger(n) || n < 0 || n > 3650) problems.push(problem('leadTime'))
    else leadTimeDays = n
  }
  const body = {
    name: name ?? '',
    contactPerson: text('contactPerson'),
    email,
    phoneNumber: text('phoneNumber'),
    website: text('website'),
    leadTimeDays,
    address: text('address'),
    notes: text('notes')
  }
  return problems.length ? { problems } : { body: body as unknown as Omit<Supplier, 'id'> & Record<string, unknown> }
}
