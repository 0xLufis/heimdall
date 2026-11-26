import { pickField } from './backendTicketFields'
import { isGlobalRowReadOnly } from './tenantRows'

/**
 * PKI records as the web app shows them: the backend trust store (`trusted_ca_certificates`), the
 * Heimdall issuing CA and the issued client certificates (`client_certificates`), read with either
 * JSON casing (`CertificateManagementController`, `PkiService`). The BFF reuses the input checks
 * (`server/utils/pkiBackend.ts`) so the browser and the server refuse the same input.
 */

/** Trust store sources (backend `TrustSources`). */
export const TRUST_SOURCES = ['heimdall-self-signed', 'heimdall-subordinate', 'ad', 'imported'] as const
export type TrustSource = typeof TRUST_SOURCES[number]

/** Sources an administrator may import into the trust store (`trust-store/import`). */
export const IMPORTABLE_TRUST_SOURCES = ['imported', 'ad'] as const
export type ImportableTrustSource = typeof IMPORTABLE_TRUST_SOURCES[number]

/** Trust store statuses: Active and Superseded are trusted, Disabled and PendingSignature are not. */
export type TrustStatus = 'Active' | 'Superseded' | 'Disabled' | 'PendingSignature'

export interface TrustedCa {
  id: string
  subject: string
  issuer: string | null
  thumbprint: string
  serialNumber: string | null
  source: string
  status: string
  isSelfSigned: boolean
  validFrom: string | null
  validTo: string | null
  rawPem: string | null
  csrPem: string | null
  createdBy: string | null
  notes: string | null
  createdAt: string | null
  /** The organisation whose certificates this CA vouches for; null: a platform CA trusted for every organisation. */
  organizationId: string | null
}

export interface IssuedCertificateRecord {
  id: string
  clientPcId: string | null
  commonName: string
  thumbprint: string
  issuer: string | null
  serialNumber: string | null
  status: string
  validFrom: string | null
  validTo: string | null
  profileName: string | null
  adOuPath: string | null
  isRootCa: boolean
  rawPem: string | null
  createdAt: string | null
  /** Set once revoked. */
  revokedAt: string | null
  /** RFC 5280 CRLReason name (`KeyCompromise`, `Superseded` ...). */
  revocationReason: string | null
  /** Who revoked it. */
  revokedBy: string | null
  /** Owning organisation; null = issued without one (platform administrators). */
  organizationId: string | null
}

/**
 * True when an AD OU's approval (`GET /api/v1/activedirectory/ous`, `organizationId` of the approval that
 * applies) is a global one a tenant may not change: approved, by no organisation, and the caller is
 * no platform administrator. An unapproved OU has no approval to protect (a tenant records its own).
 */
export function isGlobalOuApprovalReadOnly(ou: { isApproved?: boolean; organizationId?: string | null } | null | undefined, platformAdmin: boolean): boolean {
  return !!ou?.isApproved && isGlobalRowReadOnly(ou, platformAdmin)
}

/**
 * RFC 5280 revocation reasons the backend accepts (`X509RevocationReason` names, without
 * `RemoveFromCrl`); anything else is stored as `Unspecified`.
 */
export const REVOCATION_REASONS = [
  { value: 'Unspecified', label: 'Unspecified' },
  { value: 'KeyCompromise', label: 'Key compromise' },
  { value: 'CACompromise', label: 'CA compromise' },
  { value: 'AffiliationChanged', label: 'Affiliation changed' },
  { value: 'Superseded', label: 'Superseded' },
  { value: 'CessationOfOperation', label: 'Cessation of operation' },
  { value: 'CertificateHold', label: 'Certificate hold' },
  { value: 'PrivilegeWithdrawn', label: 'Privilege withdrawn' },
  { value: 'AACompromise', label: 'AA compromise' }
] as const
export type RevocationReason = (typeof REVOCATION_REASONS)[number]['value']

/** A known revocation reason (case-insensitive) in its canonical spelling, or null. */
export function normalizeRevocationReason(input: unknown): RevocationReason | null {
  if (typeof input !== 'string') return null
  const wanted = input.trim().toLowerCase()
  return REVOCATION_REASONS.find(r => r.value.toLowerCase() === wanted)?.value ?? null
}

/** Display label of a stored reason. */
export function revocationReasonLabel(reason: string | null | undefined): string {
  return REVOCATION_REASONS.find(r => r.value === reason)?.label ?? (reason || 'Unspecified')
}

/** Public CRL of the active Heimdall CA, served through the web app (DER, or PEM with `pem`). */
export function crlDownloadPath(format: 'der' | 'pem' = 'der'): string {
  return format === 'pem' ? '/api/v1/certificatemanagement/crl?format=pem' : '/api/v1/certificatemanagement/crl'
}

/** Result of `POST certificatemanagement/issue`; the PKCS#12 key bundle is returned once only. */
export interface IssuedCertificateResult {
  record: IssuedCertificateRecord
  certificatePem: string
  issuerPem: string
  pkcs12Base64: string | null
  pkcs12Password: string | null
}

/** Pending subordinate CA request (`root-ca/subordinate/csr`). */
export interface SubordinateCsr {
  id: string
  subject: string
  status: string
  csrPem: string
}

const text = (value: unknown): string | null => (value === undefined || value === null || value === '' ? null : String(value))

/** One trust store row (backend `TrustedCaCertificate`). */
export function normalizeTrustedCa(row: any): TrustedCa {
  return {
    id: String(pickField(row, 'id', 'Id') ?? ''),
    subject: String(pickField(row, 'subject', 'Subject') ?? ''),
    issuer: text(pickField(row, 'issuer', 'Issuer')),
    thumbprint: String(pickField(row, 'thumbprint', 'Thumbprint') ?? ''),
    serialNumber: text(pickField(row, 'serialNumber', 'SerialNumber')),
    source: String(pickField(row, 'source', 'Source') ?? 'imported'),
    status: String(pickField(row, 'status', 'Status') ?? 'Active'),
    isSelfSigned: pickField(row, 'isSelfSigned', 'IsSelfSigned') === true,
    validFrom: text(pickField(row, 'validFrom', 'ValidFrom')),
    validTo: text(pickField(row, 'validTo', 'ValidTo')),
    rawPem: text(pickField(row, 'rawPem', 'RawPem')),
    csrPem: text(pickField(row, 'csrPem', 'CsrPem')),
    createdBy: text(pickField(row, 'createdBy', 'CreatedBy')),
    notes: text(pickField(row, 'notes', 'Notes')),
    createdAt: text(pickField(row, 'createdAt', 'CreatedAt')),
    organizationId: text(pickField(row, 'organizationId', 'OrganizationId'))
  }
}

/** One issued certificate (backend `ClientCertificateRecord`; also the CA in the legacy root-ca shape). */
export function normalizeIssuedCertificate(row: any): IssuedCertificateRecord {
  return {
    id: String(pickField(row, 'id', 'Id') ?? ''),
    clientPcId: text(pickField(row, 'clientPcId', 'ClientPcId')),
    commonName: String(pickField(row, 'commonName', 'CommonName') ?? ''),
    thumbprint: String(pickField(row, 'thumbprint', 'Thumbprint') ?? ''),
    issuer: text(pickField(row, 'issuer', 'Issuer')),
    serialNumber: text(pickField(row, 'serialNumber', 'SerialNumber')),
    status: String(pickField(row, 'status', 'Status') ?? 'Active'),
    validFrom: text(pickField(row, 'validFrom', 'ValidFrom')),
    validTo: text(pickField(row, 'validTo', 'ValidTo')),
    profileName: text(pickField(row, 'profileName', 'ProfileName')),
    adOuPath: text(pickField(row, 'adOuPath', 'AdOuPath')),
    isRootCa: pickField(row, 'isRootCa', 'IsRootCa') === true,
    rawPem: text(pickField(row, 'rawPem', 'RawPem')),
    createdAt: text(pickField(row, 'createdAt', 'CreatedAt')),
    revokedAt: text(pickField(row, 'revokedAt', 'RevokedAt')),
    revocationReason: text(pickField(row, 'revocationReason', 'RevocationReason')),
    revokedBy: text(pickField(row, 'revokedBy', 'RevokedBy')),
    organizationId: text(pickField(row, 'organizationId', 'OrganizationId'))
  }
}

export function normalizeIssueResult(res: any): IssuedCertificateResult {
  return {
    record: normalizeIssuedCertificate(pickField(res, 'record', 'Record') ?? {}),
    certificatePem: String(pickField(res, 'certificatePem', 'CertificatePem') ?? ''),
    issuerPem: String(pickField(res, 'issuerPem', 'IssuerPem') ?? ''),
    pkcs12Base64: text(pickField(res, 'pkcs12Base64', 'Pkcs12Base64')),
    pkcs12Password: text(pickField(res, 'pkcs12Password', 'Pkcs12Password'))
  }
}

export function normalizeSubordinateCsr(res: any): SubordinateCsr {
  return {
    id: String(pickField(res, 'id', 'Id') ?? ''),
    subject: String(pickField(res, 'subject', 'Subject') ?? ''),
    status: String(pickField(res, 'status', 'Status') ?? 'PendingSignature'),
    csrPem: String(pickField(res, 'csrPem', 'CsrPem') ?? '')
  }
}

/** True for Heimdall's own CA rows (self-signed root or subordinate CA). */
export function isHeimdallSource(source: string | null | undefined): boolean {
  return source === 'heimdall-self-signed' || source === 'heimdall-subordinate'
}

/** True when chain validation trusts the row (Active or Superseded). */
export function isTrusted(status: string | null | undefined): boolean {
  return status === 'Active' || status === 'Superseded'
}

const SOURCE_LABELS: Record<string, string> = {
  'heimdall-self-signed': 'Heimdall root (self-signed)',
  'heimdall-subordinate': 'Heimdall subordinate CA',
  ad: 'Active Directory CA',
  imported: 'Imported CA'
}

export function trustSourceLabel(source: string): string {
  return SOURCE_LABELS[source] ?? source
}

/** What a trust-store CA without an organisation is: trusted for (and mapping into) every organisation. */
export const PLATFORM_TRUST_LABEL = 'Platform (all organisations)'

/** The organisation a trust-store CA is bound to, by name (the id when it is not listed), or {@link PLATFORM_TRUST_LABEL}. */
export function trustOrganizationLabel(organizationId: string | null | undefined, names: Readonly<Record<string, string>> = {}): string {
  const id = typeof organizationId === 'string' ? organizationId.trim() : ''
  return id ? (names[id] || id) : PLATFORM_TRUST_LABEL
}

/**
 * True when the CA's organisation can be changed (`PUT trust-store/{id}/organization`): external (AD or imported)
 * CAs only; Heimdall's own CAs always serve every organisation and the backend refuses to bind them.
 */
export function canBindTrustOrganization(row: Pick<TrustedCa, 'source' | 'status'>): boolean {
  return !isHeimdallSource(row.source) && row.status !== 'PendingSignature'
}

/**
 * The `organizationId` a trust-store write sends: a trimmed id, or null for a platform CA (absent, empty or blank).
 * `problem` for a value that is no organisation id (not a string, or longer than the backend's 255 characters).
 */
export function trustOrganizationInput(value: unknown): { organizationId: string | null; problem: string | null } {
  if (value === undefined || value === null) return { organizationId: null, problem: null }
  if (typeof value !== 'string') return { organizationId: null, problem: 'organizationId must be a string or null.' }
  const id = value.trim()
  if (id.length > 255) return { organizationId: null, problem: 'organizationId must be at most 255 characters.' }
  return { organizationId: id || null, problem: null }
}

/** The pending subordinate request in a trust store listing, if any. */
export function pendingSubordinate(rows: TrustedCa[]): TrustedCa | undefined {
  return rows.find(r => r.status === 'PendingSignature')
}

/** Whole days until `validTo` (negative when expired); `null` without a date. */
export function daysUntil(validTo: string | null | undefined, now: Date = new Date()): number | null {
  if (!validTo) return null
  const end = Date.parse(validTo)
  if (Number.isNaN(end)) return null
  return Math.floor((end - now.getTime()) / 86_400_000)
}

/** Expiry state for colour coding: expired, expiring within 30 days, or ok. */
export function expiryState(validTo: string | null | undefined, now: Date = new Date()): 'expired' | 'expiring' | 'ok' | 'unknown' {
  const days = daysUntil(validTo, now)
  if (days === null) return 'unknown'
  if (days < 0) return 'expired'
  if (days <= 30) return 'expiring'
  return 'ok'
}

// ------------------------------------------------------------------ input checks (browser and BFF)

const PEM_CERT = /-----BEGIN CERTIFICATE-----[\s\S]+?-----END CERTIFICATE-----/g
const MAX_PEM_LENGTH = 256 * 1024

/** Number of PEM certificate blocks in `pem`. */
export function countPemCertificates(pem: string | null | undefined): number {
  return (pem ?? '').match(PEM_CERT)?.length ?? 0
}

/**
 * Why `pem` cannot be sent as a certificate bundle, or `null` when it can: at least one
 * `BEGIN CERTIFICATE` block, nothing private, bounded size. The backend still parses and checks it.
 */
export function certificatePemProblem(pem: unknown, what = 'Certificate PEM'): string | null {
  if (typeof pem !== 'string' || !pem.trim()) return `${what} is required.`
  if (pem.length > MAX_PEM_LENGTH) return `${what} is larger than ${MAX_PEM_LENGTH / 1024} KB.`
  if (/PRIVATE KEY-----/.test(pem)) return `${what} contains a private key; paste certificates only.`
  if (countPemCertificates(pem) === 0) return `${what} contains no "-----BEGIN CERTIFICATE-----" block.`
  return null
}

/** Why `csr` is not a PKCS#10 request, or `null`. */
export function csrPemProblem(csr: unknown): string | null {
  if (csr === undefined || csr === null || csr === '') return null
  if (typeof csr !== 'string' || csr.length > MAX_PEM_LENGTH) return 'The certificate request is not valid PEM text.'
  if (/PRIVATE KEY-----/.test(csr)) return 'The certificate request contains a private key; send the CSR only.'
  if (!/-----BEGIN (NEW )?CERTIFICATE REQUEST-----/.test(csr)) return 'The certificate request has no "-----BEGIN CERTIFICATE REQUEST-----" block.'
  return null
}

/** Why `subject` is not an X.500 name Heimdall accepts (`CN=...[, O=...]`), or `null` when empty or fine. */
export function subjectProblem(subject: unknown): string | null {
  if (subject === undefined || subject === null || subject === '') return null
  if (typeof subject !== 'string' || subject.length > 400) return 'The subject is too long.'
  if (!/^\s*CN\s*=\s*[^,=]+/i.test(subject)) return 'The subject must start with CN=, e.g. "CN=Heimdall Issuing CA, O=Factory".'
  if (/[\r\n\0]/.test(subject)) return 'The subject must be a single line.'
  return null
}

export type IssueKind = 'user' | 'computer'

export interface IssueRequest {
  kind: IssueKind
  commonName?: string
  userPrincipalName?: string
  email?: string
  hostname?: string
  machineIdentifier?: string
  clientPcId?: string
  validityDays?: number
  profileName?: string
  csrPem?: string
}

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const trimmed = (value: unknown, max = 255): string | undefined =>
  typeof value === 'string' && value.trim() ? value.trim().slice(0, max) : undefined

/**
 * The issuance request the backend gets (`IssueCertificateRequest`), or the reason it is refused.
 * Only user and computer certificates: the server certificate is Heimdall's own.
 */
export function buildIssueRequest(body: any): { request: IssueRequest } | { problem: string } {
  const kind = String(body?.kind ?? '').toLowerCase()
  if (kind !== 'user' && kind !== 'computer') return { problem: 'Kind must be "user" or "computer".' }
  const request: IssueRequest = {
    kind,
    commonName: trimmed(body?.commonName),
    userPrincipalName: trimmed(body?.userPrincipalName),
    email: trimmed(body?.email),
    hostname: trimmed(body?.hostname),
    machineIdentifier: trimmed(body?.machineIdentifier),
    profileName: trimmed(body?.profileName, 128)
  }
  if (kind === 'user' && !request.userPrincipalName && !request.email) {
    return { problem: 'A user certificate needs a user principal name or an e-mail address.' }
  }
  if (kind === 'computer' && !request.hostname && !request.commonName) {
    return { problem: 'A computer certificate needs a hostname.' }
  }
  if (request.email && !/^[^@\s]+@[^@\s]+$/.test(request.email)) return { problem: 'The e-mail address is not valid.' }
  if (body?.clientPcId !== undefined && body?.clientPcId !== null && body?.clientPcId !== '') {
    // The backend refuses it too (review r9 D-1): a user certificate bound to a PC would take over the PC's
    // workstation identity, kiosk sign-in included.
    if (kind === 'user') return { problem: 'A user certificate is not bound to a client PC; issue a computer certificate for the client PC.' }
    if (typeof body.clientPcId !== 'string' || !GUID.test(body.clientPcId)) return { problem: 'clientPcId must be a GUID.' }
    request.clientPcId = body.clientPcId
  }
  if (body?.validityDays !== undefined && body?.validityDays !== null && body?.validityDays !== '') {
    const days = Number(body.validityDays)
    if (!Number.isInteger(days) || days < 1 || days > 3650) return { problem: 'Validity must be 1 to 3650 days.' }
    request.validityDays = days
  }
  const csrProblem = csrPemProblem(body?.csrPem)
  if (csrProblem) return { problem: csrProblem }
  if (body?.csrPem) request.csrPem = body.csrPem
  return { request }
}

/**
 * Why a tenant's user certificate would be refused for the names it carries, or null. Mirrors the backend
 * (`PkiService`, review r9 D-3): outside the platform scope every UPN and e-mail of a user certificate is the e-mail
 * of a member of the caller's organisation (compared without case). `memberEmails` null = the member list is not
 * known (not loaded, or the load failed): refused, fail closed. `platformScope` (plant-wide access, the backend's
 * unscoped caller) is not restricted. An empty name set is left to {@link buildIssueRequest}.
 */
export function userCertificateNameProblem(
  names: { userPrincipalName?: string | null; email?: string | null },
  memberEmails: readonly string[] | null,
  platformScope: boolean
): string | null {
  if (platformScope) return null
  const given = [names.userPrincipalName, names.email].map(n => (typeof n === 'string' ? n.trim() : '')).filter(Boolean)
  if (given.length === 0) return null
  if (!memberEmails) return 'The members of your organisation could not be loaded; a user certificate names one of them.'
  const known = new Set(memberEmails.map(e => e.trim().toLowerCase()))
  const foreign = given.find(n => !known.has(n.toLowerCase()))
  return foreign ? `A user certificate of your organisation names one of its members: '${foreign}' is not the e-mail of a member of your organisation.` : null
}

// ------------------------------------------------------------------ certificate page

/** The state of an issued certificate in one word: revoked wins over expired, expired over expiring. */
export function certificateState(c: Pick<IssuedCertificateRecord, 'status' | 'validTo'>, now: Date = new Date()): { label: string; tone: 'ok' | 'warn' | 'bad' | 'neutral' } {
  if (c.status === 'Revoked') return { label: 'Revoked', tone: 'bad' }
  const expiry = expiryState(c.validTo, now)
  if (expiry === 'expired') return { label: 'Expired', tone: 'neutral' }
  if (expiry === 'expiring') return { label: 'Expires soon', tone: 'warn' }
  return { label: c.status || 'Active', tone: c.status === 'Active' || !c.status ? 'ok' : 'neutral' }
}

/** "in 212 days", "today", "34 days ago"; empty without a date. */
export function validityRemaining(validTo: string | null | undefined, now: Date = new Date()): string {
  const days = daysUntil(validTo, now)
  if (days === null) return ''
  if (days === 0) return 'today'
  return days > 0 ? `in ${days} ${days === 1 ? 'day' : 'days'}` : `${-days} ${days === -1 ? 'day' : 'days'} ago`
}

const commonNameOf = (dn: string | null | undefined): string => {
  const match = /(?:^|,)\s*CN\s*=\s*([^,]+)/i.exec(dn ?? '')
  return (match?.[1] ?? dn ?? '').trim()
}
const sameName = (a: string | null | undefined, b: string | null | undefined): boolean => {
  const x = commonNameOf(a).toLowerCase()
  return !!x && x === commonNameOf(b).toLowerCase()
}

export interface ChainLink {
  role: 'certificate' | 'issuing-ca' | 'anchor'
  subject: string
  thumbprint: string | null
  validTo: string | null
  /** Trusted (in the trust store and enabled), not trusted, or unknown to this installation. */
  trust: 'trusted' | 'untrusted' | 'unknown'
  note: string
}

/**
 * The chain of an issued certificate as this installation knows it: the certificate, the CA that
 * issued it (the Heimdall CA or a trust-store entry whose subject is the certificate's issuer), and
 * that CA's own issuer up to a self-signed anchor in the trust store. Names are matched by common
 * name: the browser does not verify signatures, so a link the store does not hold is "unknown".
 */
export function certificateChain(certificate: IssuedCertificateRecord, ca: IssuedCertificateRecord | null, trustStore: readonly TrustedCa[]): ChainLink[] {
  const chain: ChainLink[] = [{
    role: 'certificate', subject: certificate.commonName, thumbprint: certificate.thumbprint || null, validTo: certificate.validTo,
    trust: certificate.status === 'Revoked' ? 'untrusted' : 'trusted', note: certificate.status === 'Revoked' ? 'revoked' : 'this certificate'
  }]
  let issuer = certificate.issuer
  const seen = new Set<string>()
  for (let depth = 0; depth < 6 && issuer; depth++) {
    const entry = trustStore.find(t => sameName(t.subject, issuer) && !seen.has(t.id))
    const isCa = !entry && ca && sameName(ca.commonName, issuer)
    if (!entry && !isCa) {
      chain.push({ role: 'issuing-ca', subject: commonNameOf(issuer), thumbprint: null, validTo: null, trust: 'unknown', note: 'not in the trust store' })
      break
    }
    if (entry) {
      seen.add(entry.id)
      chain.push({
        role: entry.isSelfSigned ? 'anchor' : 'issuing-ca', subject: commonNameOf(entry.subject), thumbprint: entry.thumbprint, validTo: entry.validTo,
        trust: isTrusted(entry.status) ? 'trusted' : 'untrusted',
        note: `${trustSourceLabel(entry.source)}${entry.isSelfSigned ? ', self-signed root' : ''}${isTrusted(entry.status) ? '' : `, ${entry.status}`}`
      })
      if (entry.isSelfSigned) break
      issuer = entry.issuer
    } else {
      chain.push({ role: 'issuing-ca', subject: ca!.commonName, thumbprint: ca!.thumbprint || null, validTo: ca!.validTo, trust: 'trusted', note: 'Heimdall CA' })
      issuer = sameName(ca!.issuer, ca!.commonName) ? null : ca!.issuer
    }
  }
  return chain
}
