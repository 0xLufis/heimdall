/**
 * Saves text or base64 bytes as a file in the browser (PEM certificates, CSRs, PKCS#12 bundles).
 * No Vue state; a no-op outside the browser.
 */

function save(blob: Blob, fileName: string): void {
  if (typeof document === 'undefined' || typeof URL?.createObjectURL !== 'function') return
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = fileName
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}

/** Saves `text` as `fileName` with the given media type. */
export function downloadText(text: string, fileName: string, type = 'text/plain'): void {
  save(new Blob([text], { type }), fileName)
}

/** Decodes base64 to bytes (throws on invalid input). */
export function base64ToBytes(base64: string): Uint8Array {
  const binary = atob(base64.replace(/\s+/g, ''))
  const bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i)
  return bytes
}

/** Saves base64-encoded bytes as `fileName`. */
export function downloadBase64(base64: string, fileName: string, type = 'application/octet-stream'): void {
  save(new Blob([base64ToBytes(base64) as BlobPart], { type }), fileName)
}

/** A file-name-safe version of `name` (letters, digits, dot, dash, underscore). */
export function safeFileName(name: string, fallback = 'certificate'): string {
  const cleaned = name.replace(/[^A-Za-z0-9._-]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 80)
  return cleaned || fallback
}
