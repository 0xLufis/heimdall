/**
 * A station's 3D model link (`metadata.model3dUrl`). The viewer loads glTF only and only from the
 * web UI's own origin (`resolveSameOriginModelUrl`), so a link is stored as a same-origin path:
 * `/models/op20.glb`. An absolute URL on `origin` is reduced to its path; anything else is refused.
 */
export type StationModelUrlCheck = { ok: true; value: string | null } | { ok: false; error: string }

const MODEL_EXTENSIONS = /\.(glb|gltf)$/i

export function validateStationModelUrl(input: unknown, origin?: string): StationModelUrlCheck {
  const raw = typeof input === 'string' ? input.trim() : ''
  if (!raw) return { ok: true, value: null }
  if (raw.length > 2048) return { ok: false, error: 'The link is too long.' }

  let path = raw
  if (/^[a-z][a-z0-9+.-]*:/i.test(raw)) {
    let url: URL
    try {
      url = new URL(raw)
    } catch {
      return { ok: false, error: 'The link is not a valid URL.' }
    }
    if (!origin || url.origin !== new URL(origin).origin) {
      return { ok: false, error: 'Models are loaded from this web UI only: use a path such as /models/station.glb.' }
    }
    path = `${url.pathname}${url.search}`
  }
  if (!path.startsWith('/') || path.startsWith('//')) return { ok: false, error: 'Use a path on this web UI, starting with /.' }
  if (path.includes('..') || path.includes('\\')) return { ok: false, error: 'The path may not contain .. or backslashes.' }
  if (!MODEL_EXTENSIONS.test(path.split('?')[0]!)) return { ok: false, error: 'The viewer loads glTF models (.glb or .gltf).' }
  return { ok: true, value: path }
}
