/**
 * A station's 3D model link (`metadata.model3dUrl`). The viewer loads glTF only and only from the
 * web UI's own origin (`resolveSameOriginModelUrl`), so a link is stored as a same-origin path:
 * `/models/op20.glb`. An absolute URL on `origin` is reduced to its path; anything else is refused.
 *
 * An uploaded model is stored by the backend, which points the link at its own content path
 * `/api/v1/machine/{id}/model`, which the browser loads on the web origin. Links saved while the BFF served the
 * file (`/api/machines/{id}/model`) are still accepted and read from the backend path (`stationModelViewUrl`).
 */
/** Why a link was refused: the UI shows `machines.modelLink.invalid.<code>`; `error` is the English sentence (BFF). */
export type StationModelUrlProblem = 'tooLong' | 'notUrl' | 'otherOrigin' | 'notPath' | 'unsafePath' | 'notGltf'
export type StationModelUrlCheck = { ok: true; value: string | null } | { ok: false; code: StationModelUrlProblem; error: string }

const MODEL_EXTENSIONS = /\.(glb|gltf)$/i
const GUID = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
/** Content path of an uploaded model: the backend's, or the BFF's former one (`/api/machines/...`). */
const STORED_MODEL_PATH = new RegExp(`^/api/(?:v1/machine|machines)/(${GUID})/model$`, 'i')

/** File types the model upload accepts (the backend also stores STL, which the glTF viewer cannot show). */
export const STATION_MODEL_UPLOAD_ACCEPT = '.glb,.gltf'
export const MAX_STATION_MODEL_BYTES = 50 * 1024 * 1024

/** True when the link points at an uploaded (stored) model rather than a static file. */
export function isStoredStationModelPath(url: string | null | undefined): boolean {
  return !!url && STORED_MODEL_PATH.test(url.trim())
}

/** The web-origin path of a station's uploaded model (the backend's content endpoint). */
export function stationModelContentPath(stationId: string): string {
  return `/api/v1/machine/${encodeURIComponent(stationId)}/model`
}

/**
 * The URL the browser loads a model link from: a stored-model path (the backend's, or the BFF's former
 * `/api/machines/{id}/model`) becomes the backend's content path; other links are unchanged.
 */
export function stationModelViewUrl(url: string | null | undefined): string | null {
  if (!url) return null
  const match = STORED_MODEL_PATH.exec(url.trim())
  return match ? stationModelContentPath(match[1]!.toLowerCase()) : url
}

export function validateStationModelUrl(input: unknown, origin?: string): StationModelUrlCheck {
  const raw = typeof input === 'string' ? input.trim() : ''
  if (!raw) return { ok: true, value: null }
  if (raw.length > 2048) return { ok: false, code: 'tooLong', error: 'The link is too long.' }

  let path = raw
  if (/^[a-z][a-z0-9+.-]*:/i.test(raw)) {
    let url: URL
    try {
      url = new URL(raw)
    } catch {
      return { ok: false, code: 'notUrl', error: 'The link is not a valid URL.' }
    }
    if (!origin || url.origin !== new URL(origin).origin) {
      return { ok: false, code: 'otherOrigin', error: 'Models are loaded from this web UI only: use a path such as /models/station.glb.' }
    }
    path = `${url.pathname}${url.search}`
  }
  if (!path.startsWith('/') || path.startsWith('//')) return { ok: false, code: 'notPath', error: 'Use a path on this web UI, starting with /.' }
  if (path.includes('..') || path.includes('\\')) return { ok: false, code: 'unsafePath', error: 'The path may not contain .. or backslashes.' }
  if (STORED_MODEL_PATH.test(path)) return { ok: true, value: path }
  if (!MODEL_EXTENSIONS.test(path.split('?')[0]!)) return { ok: false, code: 'notGltf', error: 'The viewer loads glTF models (.glb or .gltf).' }
  return { ok: true, value: path }
}
