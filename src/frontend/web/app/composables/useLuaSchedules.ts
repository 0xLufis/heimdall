import { ref } from 'vue'
import type {
  LuaSchedule,
  LuaScheduleDefinition,
  LuaSchedulePreview,
  LuaScheduleUpsert,
  LuaScriptRun,
  LuaScriptRunPage
} from '~/types/lua'
import { fetchErrorMessage } from '~/utils/fetchError'
import { getMaintenanceService } from '~/services/maintenance'

const BASE = '/api/v1/lua'
const scriptPath = (id: string) => `${BASE}/scripts/${encodeURIComponent(id)}`

/**
 * Schedules and run history of Lua scripts (`LuaScheduleController` through the BFF's `/api/v1/lua` proxy).
 * Calls throw on failure (the message is in `error`) except `preview`, which answers the backend's 400 reason.
 */
export function useLuaSchedules() {
  const schedules = ref<LuaSchedule[]>([])
  const loading = ref(false)
  const error = ref<string | null>(null)

  async function guarded<T>(work: () => Promise<T>, fallback: string): Promise<T> {
    error.value = null
    try {
      return await work()
    } catch (caught) {
      error.value = fetchErrorMessage(caught, fallback)
      throw caught
    }
  }

  /** Overview: every scheduled script with its next run. */
  const fetchSchedules = async () => {
    loading.value = true
    try {
      schedules.value = await guarded(() => $fetch<LuaSchedule[]>(`${BASE}/schedules`), 'Failed to load the schedules')
    } finally {
      loading.value = false
    }
  }

  const replace = (schedule: LuaSchedule) => {
    const index = schedules.value.findIndex(s => s.scriptId === schedule.scriptId)
    if (index >= 0) schedules.value.splice(index, 1, schedule)
    else if (schedule.configured || schedule.scriptScheduled) schedules.value.push(schedule)
  }

  const getSchedule = (scriptId: string) =>
    guarded(() => $fetch<LuaSchedule>(`${scriptPath(scriptId)}/schedule`), 'Failed to load the schedule')

  const saveSchedule = async (scriptId: string, body: LuaScheduleUpsert) => {
    const saved = await guarded(() => $fetch<LuaSchedule>(`${scriptPath(scriptId)}/schedule`, { method: 'PUT', body }), 'Failed to save the schedule')
    replace(saved)
    return saved
  }

  const setPaused = async (scriptId: string, paused: boolean) => {
    const saved = await guarded(
      () => $fetch<LuaSchedule>(`${scriptPath(scriptId)}/schedule/${paused ? 'pause' : 'resume'}`, { method: 'POST' }),
      paused ? 'Failed to pause the schedule' : 'Failed to resume the schedule'
    )
    replace(saved)
    return saved
  }

  const runNow = (scriptId: string) =>
    guarded(() => $fetch<LuaScriptRun>(`${scriptPath(scriptId)}/schedule/run-now`, { method: 'POST' }), 'Failed to run the script')

  const listRuns = (scriptId: string, page = 1, pageSize = 20) =>
    guarded(() => $fetch<LuaScriptRunPage>(`${scriptPath(scriptId)}/runs`, { query: { page, pageSize } }), 'Failed to load the run history')

  /** The next runs of a definition, or the backend's reason it is invalid. */
  const preview = async (definition: LuaScheduleDefinition, count = 5): Promise<{ preview?: LuaSchedulePreview; error?: string }> => {
    try {
      return { preview: await $fetch<LuaSchedulePreview>(`${BASE}/schedules/preview`, { method: 'POST', body: { ...definition, count } }) }
    } catch (caught) {
      return { error: fetchErrorMessage(caught, 'The schedule could not be checked') }
    }
  }

  /**
   * Calls `handler` for every `LuaScriptRunFinished` the hub delivers; returns the unsubscribe function. A no-op
   * without a hub (SSR, tests).
   */
  const onRunFinished = (handler: (run: LuaScriptRun) => void): (() => void) => {
    if (typeof window === 'undefined') return () => {}
    try {
      return getMaintenanceService().subscribeToEvents((event) => {
        if (event.type === 'LuaScriptRunFinished' && event.luaRun) handler(event.luaRun)
      })
    } catch {
      return () => {}
    }
  }

  return { schedules, loading, error, fetchSchedules, getSchedule, saveSchedule, setPaused, runNow, listRuns, preview, onRunFinished }
}
