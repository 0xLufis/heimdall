import { apiV1 } from '~/utils/apiV1'
import { ref, onMounted, onUnmounted, getCurrentInstance } from 'vue'
import type { IndustrialController } from '~/types/domain'
import { getMaintenanceService } from '~/services/maintenance'
import { applyAgentLifecycleEvent, lifecycleFromSystemMetadata, lifecycleTimelineFromSystemMetadata } from '~/utils/agentLifecycle'
import { agentClockOffset } from '~/utils/agentClock'
import { applyTelemetryBroadcast, keepNewerLiveFields } from '~/utils/controllerTelemetry'
import { asFetchError } from '~/utils/fetchError'
import { reconcileById } from '~/utils/reconcileById'
import { realOrganizationId } from '~/utils/tenantRows'

let pollTimer: ReturnType<typeof setInterval> | null = null
// Components currently relying on the shared poll timer; it stops with the last one.
let pollSubscribers = 0
// One hub subscription for every mounted consumer: AgentLifecycleChanged updates the shared list.
let lifecycleUnsubscribe: (() => void) | null = null
let lifecycleSubscribers = 0

export interface UseControllersOptions {
  /** Keep the shared fleet list fresh with a 5 s poll while mounted (default true). */
  poll?: boolean
}

export const useControllers = (options: UseControllersOptions = {}) => {
  const shouldPoll = options.poll !== false
  const controllers = useState<IndustrialController[]>('global_controllers', () => [])
  const selectedController = useState<IndustrialController | null>('global_selected_controller', () => null)
  const isLoading = ref<boolean>(false)
  const lastSyncedAt = ref<Date | null>(null)
  const error = ref<string | null>(null)

  const isOnline = (lastOnline: string | null | undefined): boolean => {
    if (!lastOnline) return false
    const date = new Date(lastOnline)
    const now = new Date()
    return (now.getTime() - date.getTime()) < (5 * 60 * 1000) // Online within 5 minutes
  }

  const fetchControllers = async (silent: boolean = false) => {
    if (!silent) isLoading.value = true
    error.value = null
    try {
      const data = await apiV1<any[]>('ClientPc')
      // Merged into the list on screen (reconcileById): the 5 s poll used to replace every
      // controller object and re-render every card of the fleet, whether anything changed or not.
      const fetched: IndustrialController[] = (data || []).map((c: any) => ({
        id: c.id || c.Id,
        name: c.name || c.hostname || 'Controller',
        displayName: c.displayName || c.hostname,
        hostname: c.hostname || c.name || 'Unknown Host',
        macAddress: c.macAddress || '',
        ipAddress: c.systemMetadata?.IPAddress || c.ipAddress || undefined,
        osVersion: c.systemMetadata?.OsVersion || c.osVersion || (c.inventoryItems || c.InventoryItems || []).find((i: any) => i.name === 'Software')?.metadata?.OsVersion || undefined,
        machineIdentifier: c.machineIdentifier,
        pinnedObjectHandle: c.pinnedObjectHandle,
        lastOnline: c.lastOnline || c.lastSeen,
        lastSeen: c.lastSeen || c.lastOnline,
        // Null for a PC without an organisation (older backends answer "Heimdall Root").
        organizationId: realOrganizationId(c.organizationId),
        controlledMachines: c.machines || c.controlledMachines || [],
        machines: c.machines || c.controlledMachines || [],
        responsibleTeams: c.responsibleTeams || [],
        inventoryItems: c.inventoryItems || c.InventoryItems || [],
        // The agent's last report and disk info: the telemetry card's PLC drivers, reported system
        // info, remote-desktop endpoint and disk rows read them (they were dropped here before).
        systemMetadata: c.systemMetadata && typeof c.systemMetadata === 'object' ? c.systemMetadata : undefined,
        freeDiskSpace: c.freeDiskSpace || undefined,
        adOuPath: c.adOuPath || c.AdOuPath || c.systemMetadata?.AdOuPath || '',
        agentLifecycle: lifecycleFromSystemMetadata(c.systemMetadata),
        agentLifecycleTimeline: lifecycleTimelineFromSystemMetadata(c.systemMetadata),
        // Null when the backend has had no live report of the PC since it started: no clock warning then.
        agentClockOffsetSeconds: agentClockOffset(c.agentClockOffsetSeconds),
        ouTags: c.ouTags || c.OuTags || (typeof c.ouTagsJson === 'string' ? (() => { try { return JSON.parse(c.ouTagsJson) } catch { return {} } })() : (c.ouTagsJson || {})),
        telemetry: {
          cpuUsagePercent: c.resourceAverages?.cpuUsageAverage,
          ramUsagePercent: c.resourceAverages?.ramUsageAverage,
          diskSpace: c.freeDiskSpace,
          beckhoffRT: c.systemMetadata?.BeckhoffRT,
          ipAddress: c.systemMetadata?.IPAddress || c.ipAddress,
          isOnline: isOnline(c.lastOnline || c.lastSeen)
        }
      }))
      // A report the screen already shows (TelemetryReceived) is newer than the cached list: keep its values.
      const onScreen = new Map(controllers.value.map(c => [c.id, c]))
      controllers.value = reconcileById(controllers.value, fetched.map(c => keepNewerLiveFields(onScreen.get(c.id), c)))
      lastSyncedAt.value = new Date()

      // If a controller is selected, update its reference in place
      if (selectedController.value) {
        const updated = controllers.value.find(c => c.id === selectedController.value?.id)
        if (updated) selectedController.value = updated
      }
    } catch (caught) {
      const e = asFetchError(caught)
      if (!silent) error.value = e?.message || 'Failed to fetch controllers'
    } finally {
      if (!silent) isLoading.value = false
    }
  }

  /**
   * Queues UPDATE_CONFIG for one agent. The backend signs the command (no client signature); a 503
   * means it has no signing key - see describeAgentCommandError.
   */
  const queueAgentCommand = async (controllerId: string, payload: unknown) => {
    return await apiV1(`AgentCommand/${encodeURIComponent(controllerId)}/update-config`, {
      method: 'POST',
      body: { config: payload }
    })
  }

  /**
   * Sets the controller's floor-plan pin (an empty handle unpins it). Station associations are
   * replaced only when `machineIds` is passed; omitting it leaves them untouched, so unpinning a
   * controller does not also detach it from its stations.
   */
  const updateControllerPin = async (controllerId: string, handle: string, machineIds?: string[]) => {
    const pc = controllers.value.find(c => c.id === controllerId)
    if (!pc) return

    const payload: Record<string, unknown> = {
      id: pc.id,
      name: pc.name,
      hostname: pc.hostname,
      macAddress: pc.macAddress,
      pinnedObjectHandle: handle
    }
    if (machineIds) payload.controlledMachineIds = machineIds

    await apiV1(`ClientPc/${controllerId}`, {
      method: 'PUT',
      body: payload
    })
    await fetchControllers(true)
  }

  if (getCurrentInstance()) {
    onMounted(() => {
      if (controllers.value.length === 0) {
        fetchControllers(false)
      }
      if (typeof window !== 'undefined') {
        lifecycleSubscribers++
        if (!lifecycleUnsubscribe) {
          try {
            lifecycleUnsubscribe = getMaintenanceService().subscribeToEvents((event) => {
              // Every agent report: last seen, disk and CPU / RAM averages (InventoryUpdated only
              // fires when the inventory changed). Unknown controllers wait for the next poll.
              if (event.type === 'TelemetryReceived') {
                applyTelemetryBroadcast(controllers.value, event.hostname, event.mac, event.summary)
                return
              }
              if (event.type !== 'AgentLifecycleChanged' || !event.lifecycle) return
              // Unknown controller (new agent): reload the list; otherwise update it in place.
              if (!applyAgentLifecycleEvent(controllers.value, event.lifecycle)) fetchControllers(true)
            })
          } catch {
            // No maintenance service (tests / SSR): the poll keeps the list fresh.
          }
        }
      }
      if (!shouldPoll || typeof window === 'undefined') return
      pollSubscribers++
      if (!pollTimer) {
        pollTimer = setInterval(() => {
          fetchControllers(true)
        }, 5000)
      }
    })

    onUnmounted(() => {
      if (typeof window !== 'undefined') {
        lifecycleSubscribers = Math.max(0, lifecycleSubscribers - 1)
        if (lifecycleSubscribers === 0 && lifecycleUnsubscribe) {
          lifecycleUnsubscribe()
          lifecycleUnsubscribe = null
        }
      }
      if (!shouldPoll || typeof window === 'undefined') return
      // One consumer unmounting must not stop the poll another mounted consumer still relies on.
      pollSubscribers = Math.max(0, pollSubscribers - 1)
      if (pollSubscribers === 0 && pollTimer) {
        clearInterval(pollTimer)
        pollTimer = null
      }
    })
  }

  return {
    controllers,
    selectedController,
    isLoading,
    lastSyncedAt,
    error,
    isOnline,
    fetchControllers,
    queueAgentCommand,
    updateControllerPin
  }
}
