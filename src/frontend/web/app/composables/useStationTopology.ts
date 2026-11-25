import { apiV1 } from '~/utils/apiV1'
import { ref, toValue, watch, type MaybeRefOrGetter } from 'vue'

/**
 * One station's hardware topology (`GET /api/v1/inventory/station-tree/{id}`):
 * its controllers with their internal components, the installed serialized parts and the linked
 * 3D model. Shared by the station page and the station quick-view drawer.
 *
 * `stationId` is reactive; an empty value loads nothing (a closed drawer). A slow answer for a
 * station that is no longer shown is dropped. When the backend has no tree, the machine record's
 * own controllers are shown and nothing is invented.
 */
export interface StationTreeController {
  id: string
  name?: string
  hostname?: string
  ipAddress?: string | null
  macAddress?: string | null
  vlanId?: number | null
  pinnedObjectHandle?: string | null
  lastOnline?: string | null
  lastSeen?: string | null
  /** Hardware / software reported by the controller (older payloads call it `hardware`). */
  internalComponents?: any[]
  hardware?: any[]
}

export interface StationTree {
  stationId: string
  stationName?: string
  displayName?: string
  customIdentifier?: string
  machineType?: string
  groupId?: string
  lineName?: string
  technology?: string
  model3dUrl?: string | null
  controllers?: StationTreeController[]
  /** Serialized parts installed in the station (older payloads call it `parts`). */
  installedParts?: any[]
  parts?: any[]
}

/** Components of a tree controller, whichever field the payload used. */
export const controllerComponents = (controller: StationTreeController | null | undefined): any[] =>
  controller?.internalComponents ?? controller?.hardware ?? []

/** Installed parts of a station tree, whichever field the payload used. */
export const stationParts = (tree: StationTree | null | undefined): any[] => tree?.installedParts ?? tree?.parts ?? []

export function useStationTopology(
  stationId: MaybeRefOrGetter<string | null | undefined>,
  machine: MaybeRefOrGetter<any | null | undefined> = null
) {
  const tree = ref<StationTree | null>(null)
  const loading = ref(false)
  /** True when the backend had no tree and the machine record stands in. */
  const fromRecord = ref(false)
  // Bumped per request so a slow response for a previous station cannot overwrite the current one.
  let request = 0

  async function load(id = String(toValue(stationId) || '')) {
    if (!id) return
    const mine = ++request
    // Never keep showing the previous station's tree / 3D model while the next one loads.
    if (tree.value && String(tree.value.stationId) !== id) tree.value = null
    loading.value = true
    try {
      const res = await apiV1<StationTree>(`inventory/station-tree/${encodeURIComponent(id)}`)
      if (mine !== request) return
      if (res) {
        tree.value = res
        fromRecord.value = false
        return
      }
    } catch (err) {
      if (mine !== request) return
      console.warn('Failed to load station topology', err)
      const record = toValue(machine)
      tree.value = {
        stationId: record?.id || id,
        stationName: record?.displayName || record?.name || `Station ${id}`,
        lineName: record?.lineGroupName || record?.groupId || '',
        technology: record?.machineType || '',
        controllers: record?.controllers || [],
        installedParts: []
      }
      fromRecord.value = true
    } finally {
      if (mine === request) loading.value = false
    }
  }

  /** A new model link: show it at once (the viewer re-mounts on the URL), then re-read the tree. */
  function applyModelUrl(model3dUrl: string | null) {
    if (tree.value) tree.value = { ...tree.value, model3dUrl: model3dUrl ?? undefined }
    void load()
  }

  watch(() => String(toValue(stationId) || ''), (id, previous) => {
    if (!id) {
      request++
      loading.value = false
      return
    }
    if (id !== previous) void load(id)
  }, { immediate: true })

  return { tree, loading, fromRecord, load, applyModelUrl }
}
