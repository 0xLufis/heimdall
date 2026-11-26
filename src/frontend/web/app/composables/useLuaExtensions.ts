import { ref, computed } from 'vue'
import type {
  LuaScriptRecord,
  LuaUiExtension,
  LuaUiTargetZone,
  LuaExecutionResult
} from '~/types/lua'
import { asFetchError, fetchErrorMessage, isAccessRefused } from '~/utils/fetchError'

export function useLuaExtensions() {
  const extensions = ref<LuaUiExtension[]>([])
  const scripts = ref<LuaScriptRecord[]>([])
  const loading = ref(false)
  const executing = ref(false)
  const error = ref<string | null>(null)
  /** The script list was refused (401 / 403): the caller's role may not read scripts. */
  const listRefused = ref(false)
  const lastExecutionResult = ref<LuaExecutionResult | null>(null)

  const fetchExtensions = async (zone?: LuaUiTargetZone) => {
    loading.value = true
    error.value = null
    try {
      const data = await $fetch<LuaUiExtension[]>('/api/v1/lua/ui-extensions', {
        query: zone ? { zone } : undefined
      })
      extensions.value = data || []
    } catch (caught) {
      const err = asFetchError(caught)
      error.value = err?.message || 'Failed to fetch Lua UI extensions'
    } finally {
      loading.value = false
    }
  }

  const invokeAction = async (
    extensionId: string,
    context?: Record<string, any>
  ): Promise<LuaExecutionResult> => {
    executing.value = true
    try {
      const res = await $fetch<LuaExecutionResult>(
        `/api/v1/lua/ui-extensions/${encodeURIComponent(extensionId)}/invoke`,
        {
          method: 'POST',
          body: { context }
        }
      )
      lastExecutionResult.value = res
      return res
    } catch (caught) {
      const err = asFetchError(caught)
      const failResult: LuaExecutionResult = {
        success: false,
        error: err?.message || 'Failed to invoke Lua UI action',
        output: ''
      }
      lastExecutionResult.value = failResult
      return failResult
    } finally {
      executing.value = false
    }
  }

  const fetchScripts = async () => {
    loading.value = true
    error.value = null
    try {
      const data = await $fetch<LuaScriptRecord[]>('/api/v1/lua/scripts')
      scripts.value = data || []
      listRefused.value = false
    } catch (caught) {
      listRefused.value = isAccessRefused(caught)
      error.value = fetchErrorMessage(caught, 'Failed to fetch Lua scripts')
    } finally {
      loading.value = false
    }
  }

  const saveScript = async (script: Partial<LuaScriptRecord>) => {
    loading.value = true
    error.value = null
    try {
      if (script.id) {
        const updated = await $fetch<LuaScriptRecord>(`/api/v1/lua/scripts/${encodeURIComponent(script.id)}`, {
          method: 'PUT',
          body: script
        })
        const idx = scripts.value.findIndex(s => s.id === script.id)
        if (idx >= 0) scripts.value[idx] = updated
        return updated
      } else {
        const created = await $fetch<LuaScriptRecord>('/api/v1/lua/scripts', {
          method: 'POST',
          body: script
        })
        scripts.value.unshift(created)
        return created
      }
    } catch (caught) {
      error.value = fetchErrorMessage(caught, 'Failed to save Lua script')
      throw caught
    } finally {
      loading.value = false
    }
  }

  const deleteScript = async (id: string) => {
    loading.value = true
    error.value = null
    try {
      await $fetch(`/api/v1/lua/scripts/${encodeURIComponent(id)}`, { method: 'DELETE' })
      scripts.value = scripts.value.filter(s => s.id !== id)
    } catch (caught) {
      error.value = fetchErrorMessage(caught, 'Failed to delete Lua script')
      throw caught
    } finally {
      loading.value = false
    }
  }

  /** Runs a stored script; `dryRun` records its writes instead of applying them (`?dryRun=true`). */
  const runScript = async (id: string, context?: Record<string, any>, options: { dryRun?: boolean } = {}) => {
    executing.value = true
    try {
      const res = await $fetch<LuaExecutionResult>(`/api/v1/lua/scripts/${encodeURIComponent(id)}/run`, {
        method: 'POST',
        body: context || {},
        query: options.dryRun ? { dryRun: true } : undefined
      })
      lastExecutionResult.value = res
      return res
    } catch (caught) {
      const err = asFetchError(caught)
      const failResult: LuaExecutionResult = {
        success: false,
        error: err?.message || 'Failed to run script',
        output: ''
      }
      lastExecutionResult.value = failResult
      return failResult
    } finally {
      executing.value = false
    }
  }

  /**
   * Test run of editor code. Dry by default: reads see live data, writes come back in
   * `recordedWrites` and are not applied. `dryRun: false` applies them (EngineeringAdministration,
   * checked by the backend).
   */
  const testExecute = async (code: string, context?: Record<string, any>, options: { dryRun?: boolean } = {}) => {
    executing.value = true
    try {
      const res = await $fetch<LuaExecutionResult>('/api/v1/lua/execute', {
        method: 'POST',
        body: { code, context, dryRun: options.dryRun !== false }
      })
      lastExecutionResult.value = res
      return res
    } catch (caught) {
      const err = asFetchError(caught)
      const failResult: LuaExecutionResult = {
        success: false,
        error: err?.message || 'Failed to execute code in sandbox',
        output: ''
      }
      lastExecutionResult.value = failResult
      return failResult
    } finally {
      executing.value = false
    }
  }

  const machineExtensions = computed(() =>
    extensions.value.filter(e => e.targetZone === 'MachineDetails')
  )

  const ticketExtensions = computed(() =>
    extensions.value.filter(e => e.targetZone === 'TicketDetails')
  )

  return {
    extensions,
    scripts,
    loading,
    executing,
    error,
    listRefused,
    lastExecutionResult,
    machineExtensions,
    ticketExtensions,
    fetchExtensions,
    invokeAction,
    fetchScripts,
    saveScript,
    deleteScript,
    runScript,
    testExecute
  }
}
