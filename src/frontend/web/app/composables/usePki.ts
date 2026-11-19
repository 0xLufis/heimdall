import { computed, ref } from 'vue'
import {
  normalizeIssuedCertificate,
  normalizeTrustedCa,
  pendingSubordinate,
  type IssuedCertificateRecord,
  type IssuedCertificateResult,
  type SubordinateCsr,
  type TrustedCa
} from '~/utils/pki'
import { asFetchError } from '~/utils/fetchError'

/** Message of an h3 error answered by a BFF route. */
export function pkiErrorMessage(caught: unknown, fallback: string): string {
  const e = asFetchError(caught)
  return e.data?.statusMessage || e.statusMessage || e.data?.message || e.message || fallback
}

/**
 * PKI administration state for the PKI page (`/dashboard/admin/pki`): the Heimdall CA, the trust
 * store and the issued certificates, loaded from the BFF's `/api/pki/*` routes (ItAdministration).
 * Per caller: each `usePki()` holds its own state.
 */
export function usePki() {
  const ca = ref<IssuedCertificateRecord | null>(null)
  const trustStore = ref<TrustedCa[]>([])
  const certificates = ref<IssuedCertificateRecord[]>([])
  const loading = ref(false)
  const error = ref('')

  const pending = computed(() => pendingSubordinate(trustStore.value))

  async function loadCa() {
    ca.value = normalizeIssuedCertificate(await $fetch('/api/pki/ca'))
  }
  async function loadTrustStore() {
    trustStore.value = (await $fetch<any[]>('/api/pki/trust-store')).map(normalizeTrustedCa)
  }
  async function loadCertificates() {
    certificates.value = (await $fetch<any[]>('/api/pki/certificates')).map(normalizeIssuedCertificate)
  }

  /** Loads everything; one failing part does not hide the others (the first error is kept). */
  async function refresh() {
    loading.value = true
    error.value = ''
    const results = await Promise.allSettled([loadCa(), loadTrustStore(), loadCertificates()])
    const failed = results.find((r): r is PromiseRejectedResult => r.status === 'rejected')
    if (failed) error.value = pkiErrorMessage(failed.reason, 'The PKI state could not be loaded.')
    loading.value = false
  }

  /** Imports CA certificate(s); `organizationId` binds them to one organisation, null / omitted: platform CAs. */
  async function importTrustedCa(pem: string, source: string, notes: string, organizationId: string | null = null) {
    const rows = await $fetch<any[]>('/api/pki/trust-store', { method: 'POST', body: { pem, source, notes, organizationId } })
    await loadTrustStore()
    return rows.length
  }

  async function setTrust(id: string, enabled: boolean) {
    await $fetch(`/api/pki/trust-store/${encodeURIComponent(id)}/${enabled ? 'enable' : 'disable'}`, { method: 'POST' })
    await loadTrustStore()
  }

  /** Binds an external CA to an organisation, or makes it a platform CA again (null); platform administrators. */
  async function setTrustOrganization(id: string, organizationId: string | null) {
    await $fetch(`/api/pki/trust-store/${encodeURIComponent(id)}/organization`, { method: 'PUT', body: { organizationId } })
    await loadTrustStore()
  }

  /** Removes a CA from the trust store (platform administrators; 409 for the active Heimdall CA). */
  async function removeTrustedCa(id: string) {
    await $fetch(`/api/pki/trust-store/${encodeURIComponent(id)}`, { method: 'DELETE' })
    await loadTrustStore()
  }

  async function createSelfSignedRoot(subject: string) {
    ca.value = normalizeIssuedCertificate(await $fetch('/api/pki/ca/self-signed', { method: 'POST', body: { subject } }))
    await loadTrustStore()
  }

  async function createSubordinateCsr(subject: string): Promise<SubordinateCsr> {
    const csr = await $fetch<SubordinateCsr>('/api/pki/ca/csr', { method: 'POST', body: { subject } })
    await loadTrustStore()
    return csr
  }

  async function completeSubordinate(certificatePem: string, chainPem: string) {
    ca.value = normalizeIssuedCertificate(await $fetch('/api/pki/ca/complete', { method: 'POST', body: { certificatePem, chainPem } }))
    await loadTrustStore()
  }

  async function issue(request: Record<string, unknown>): Promise<IssuedCertificateResult> {
    const result = await $fetch<IssuedCertificateResult>('/api/pki/certificates', { method: 'POST', body: request })
    await loadCertificates()
    return result
  }

  async function revoke(id: string, reason?: string) {
    await $fetch(`/api/pki/certificates/${encodeURIComponent(id)}/revoke`, { method: 'POST', body: reason ? { reason } : {} })
    await loadCertificates()
  }

  async function fetchTrustBundle(): Promise<string> {
    return await $fetch<string>('/api/pki/trust-bundle', { responseType: 'text' })
  }

  return {
    ca, trustStore, certificates, pending, loading, error,
    refresh, importTrustedCa, setTrust, setTrustOrganization, removeTrustedCa, createSelfSignedRoot, createSubordinateCsr, completeSubordinate,
    issue, revoke, fetchTrustBundle
  }
}
