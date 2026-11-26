import { ref, computed } from 'vue'
import type { TelemetryTemplate } from '~/types/telemetry'
import { BUILTIN_TELEMETRY_TEMPLATES } from '~/utils/defaultTelemetryTemplates'
import { fetchErrorMessage, fetchErrorStatus } from '~/utils/fetchError'

const customTemplates = ref<TelemetryTemplate[]>([])

export const useTelemetryTemplates = () => {
  const isLoading = ref(false)
  const error = ref<string | null>(null)
  /** The server refused the saved templates (401/403): they are a system setting (SystemAdministration). */
  const accessDenied = ref(false)
  const isSaving = ref(false)

  const allTemplates = computed<TelemetryTemplate[]>(() => {
    return [...BUILTIN_TELEMETRY_TEMPLATES, ...customTemplates.value]
  })

  const fetchTemplates = async () => {
    isLoading.value = true
    error.value = null
    try {
      const data = await $fetch<TelemetryTemplate[]>('/api/telemetry/templates')
      if (Array.isArray(data)) {
        customTemplates.value = data
      }
    } catch (caught) {
      const status = fetchErrorStatus(caught)
      accessDenied.value = status === 401 || status === 403
      error.value = fetchErrorMessage(caught, 'Failed to fetch telemetry templates')
    } finally {
      isLoading.value = false
    }
  }

  const saveCustomTemplates = async () => {
    isSaving.value = true
    try {
      await $fetch('/api/telemetry/templates', {
        method: 'PUT',
        body: customTemplates.value
      })
      return true
    } catch (caught) {
      error.value = fetchErrorMessage(caught, 'Failed to persist templates')
      return false
    } finally {
      isSaving.value = false
    }
  }

  const addTemplate = async (template: Omit<TelemetryTemplate, 'recipeId' | 'createdAt'>) => {
    const newTemplate: TelemetryTemplate = {
      ...template,
      recipeId: `custom-tpl-${Date.now()}`,
      createdAt: new Date().toISOString(),
      updatedAt: new Date().toISOString(),
      isBuiltin: false
    }
    customTemplates.value = [newTemplate, ...customTemplates.value]
    await saveCustomTemplates()
    return newTemplate
  }

  const updateTemplate = async (recipeId: string, updates: Partial<TelemetryTemplate>) => {
    const idx = customTemplates.value.findIndex(t => t.recipeId === recipeId)
    const existing = customTemplates.value[idx]
    if (existing) {
      const updated: TelemetryTemplate = {
        ...existing,
        ...updates,
        updatedAt: new Date().toISOString()
      }
      customTemplates.value[idx] = updated
      await saveCustomTemplates()
      return updated
    }
    // If it was a built-in, convert to custom copy
    const builtin = BUILTIN_TELEMETRY_TEMPLATES.find(t => t.recipeId === recipeId)
    if (builtin) {
      const cloned: TelemetryTemplate = {
        ...builtin,
        ...updates,
        recipeId: `custom-tpl-${Date.now()}`,
        name: `${updates.name || builtin.name} (Custom)`,
        isBuiltin: false,
        createdAt: new Date().toISOString(),
        updatedAt: new Date().toISOString()
      }
      customTemplates.value = [cloned, ...customTemplates.value]
      await saveCustomTemplates()
      return cloned
    }
    return null
  }

  const deleteTemplate = async (recipeId: string) => {
    customTemplates.value = customTemplates.value.filter(t => t.recipeId !== recipeId)
    await saveCustomTemplates()
  }

  const duplicateTemplate = async (template: TelemetryTemplate) => {
    const copy: TelemetryTemplate = {
      ...template,
      recipeId: `custom-tpl-${Date.now()}`,
      name: `${template.name} (Copy)`,
      isBuiltin: false,
      createdAt: new Date().toISOString(),
      updatedAt: new Date().toISOString()
    }
    customTemplates.value = [copy, ...customTemplates.value]
    await saveCustomTemplates()
    return copy
  }

  /**
   * Preview of what a recipe would report, with RANDOM / fixed sample values: nothing is read from a
   * device. Dev builds only (`__HEIMDALL_DEV__`; the templates page shows the preview only with dev
   * features on); `null` elsewhere.
   */
  const simulateEvaluation = (template: TelemetryTemplate): Record<string, any> | null => {
    if (!__HEIMDALL_DEV__) return null
    const timestamp = new Date().toISOString()
    const simulatedPoints: Record<string, any> = {}

    for (const dp of template.dataPoints) {
      let val: any
      switch (dp.sourceType) {
        case 'BeckhoffAds':
          val = dp.dataCategory === 'DeviceState' ? 'Run' : (Math.random() * 50 + 10).toFixed(2) + ' Nm'
          break
        case 'BeckhoffEtherCat':
          val = { crcErrors: 0, state: 'OP', cycleJitterUs: (Math.random() * 10 + 2).toFixed(1) }
          break
        case 'SystemCim':
          val = dp.pointId.includes('cpu') ? (Math.random() * 25 + 10).toFixed(1) + '%' : (Math.random() * 30 + 35).toFixed(1) + '%'
          break
        case 'SystemDisk':
          val = { 'C:': { freeGb: 48.2, totalGb: 256.0 }, 'D:': { freeGb: 82.5, totalGb: 512.0 } }
          break
        case 'OpcUaSubscription':
          val = { node: dp.pathOrSymbol, value: 'Operational', quality: 'Good_192' }
          break
        case 'ModbusTcp':
          val = [230.5, 231.2, 229.8, 14.8, 50.01]
          break
        default:
          val = 'OK'
      }
      simulatedPoints[dp.pointId] = {
        name: dp.name,
        category: dp.dataCategory,
        priority: dp.egressPriority,
        value: val,
        timestamp
      }
    }

    return {
      simulated: true,
      recipeId: template.recipeId,
      version: template.version,
      name: template.name,
      evaluatedAt: timestamp,
      targetPlatform: template.targetSelector.osPlatform,
      probesExecuted: template.dataPoints.length,
      payload: simulatedPoints
    }
  }

  const activeTemplate = ref<TelemetryTemplate | null>(BUILTIN_TELEMETRY_TEMPLATES[0] || null)

  const setActiveTemplate = (tmpl: TelemetryTemplate) => {
    activeTemplate.value = tmpl
  }

  return {
    allTemplates,
    templates: allTemplates,
    activeTemplate,
    setActiveTemplate,
    customTemplates,
    isLoading,
    isSaving,
    error,
    accessDenied,
    fetchTemplates,
    addTemplate,
    updateTemplate,
    deleteTemplate,
    duplicateTemplate,
    simulateEvaluation
  }
}
