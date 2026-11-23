import { ref, computed } from 'vue'
import type {
  InventoryPart,
  AssetTemplateDefinition,
  MachineSparePartItem,
  SparePartsReportingSummary,
  PartAuditRecord,
  PartUsageCostCenter,
  PartLifecycleCondition,
  PartOperationalState,
  MachineDocumentImportPayload,
  MachineDocumentImportResult
} from '~/types/inventory'
import { useAuthSession } from '~/composables/useAuthSession'

/** BFF answers of the part writes (`server/api/inventory/parts/**`). */
interface PartResponse { part: InventoryPart }
/** Writes that also record an audit entry (use, serialize-on-use, lifecycle). */
interface PartRecordResponse { success: boolean; part: InventoryPart; record: PartAuditRecord }
interface TemplateResponse { template: AssetTemplateDefinition }

export function usePartsInventory() {
  const { user, userRole, isAdmin, isTechnician, isEngineer, isShiftLeader, isGroupLeader, isEngineeringAdmin, isPlantEngineeringManager, isSeniorEngineeringManager, isOperativePlanner } = useAuthSession()

  const parts = ref<InventoryPart[]>([])
  const selectedPart = ref<InventoryPart | null>(null)
  const templates = ref<AssetTemplateDefinition[]>([])
  const spareParts = ref<MachineSparePartItem[]>([])
  const sparePartsReport = ref<SparePartsReportingSummary | null>(null)
  const auditLogs = ref<PartAuditRecord[]>([])
  const loading = ref(false)
  const activeCurrency = ref<'EUR' | 'HUF' | 'USD' | 'GBP'>('EUR')
  const indexedFields = ref<{
    manufacturers: string[]
    suppliers: string[]
    categories: string[]
    locations: string[]
    costCenters: string[]
    machines: Array<{ id: string; name: string; externalId?: string | null }>
  }>({
    manufacturers: [],
    suppliers: [],
    categories: [],
    locations: [],
    costCenters: [],
    machines: []
  })

  const kpis = ref({
    totalPartsCount: 0,
    bulkCount: 0,
    serializedCount: 0,
    workingCount: 0,
    inServiceCount: 0,
    evaluationCount: 0,
    brokenCount: 0,
    newConditionCount: 0,
    usedConditionCount: 0,
    donorConditionCount: 0,
    obsoleteConditionCount: 0,
    scrapConditionCount: 0,
    lowStockAlertCount: 0,
    outOfStockAlertCount: 0,
    totalWarehouseValuationEur: 0,
    totalWarehouseValuationConverted: 0
  })

  // RBAC permissions (docs/TODO/inventory.TODO.md)
  const canUsePart = computed(() => {
    const role = (userRole.value || '').toLowerCase()
    return (
      role === 'use_part' ||
      role === 'inventory_manager' ||
      isTechnician.value ||
      isEngineer.value ||
      isShiftLeader.value ||
      isGroupLeader.value ||
      isAdmin.value
    )
  })

  const canLogPart = computed(() => {
    const role = (userRole.value || '').toLowerCase()
    return (
      role === 'log_part' ||
      role === 'inventory_manager' ||
      isTechnician.value ||
      isEngineer.value ||
      isOperativePlanner.value ||
      isAdmin.value
    )
  })

  const canManageInventory = computed(() => {
    const role = (userRole.value || '').toLowerCase()
    return (
      role === 'inventory_manager' ||
      isAdmin.value ||
      isEngineeringAdmin.value ||
      isPlantEngineeringManager.value ||
      isSeniorEngineeringManager.value
    )
  })

  // Current actor identity helper
  const getActor = () => ({
    id: user.value?.id || 'usr-current',
    name: user.value?.name || 'Technician'
  })

  // Whether this instance holds the full parts list (fetchParts). Writes refresh it only then: the
  // registry page pages through useInventoryRegistry instead and never loads the whole list.
  let partsLoaded = false
  const refreshLoadedParts = async () => {
    if (partsLoaded) await fetchParts()
  }

  /** Runs a request with `loading` set, then `refresh` (what the write changed); errors reach the caller. */
  const tracked = async <T>(request: () => Promise<T>, refresh?: () => Promise<unknown>): Promise<T> => {
    loading.value = true
    try {
      const res = await request()
      if (refresh) await refresh()
      return res
    } finally {
      loading.value = false
    }
  }

  // -------------------------------------------------------------------------
  // Parts Fetch & Filtering
  // -------------------------------------------------------------------------
  const fetchParts = async (filters: Record<string, unknown> = {}) => {
    loading.value = true
    try {
      const res = await $fetch<{ parts?: InventoryPart[]; kpis?: typeof kpis.value }>('/api/inventory/parts', {
        method: 'GET',
        params: {
          ...filters,
          currency: activeCurrency.value
        }
      })
      if (res) {
        partsLoaded = true
        parts.value = res.parts || []
        if (res.kpis) {
          kpis.value = res.kpis
        }
      }
    } catch (err) {
      console.error('[usePartsInventory] fetchParts error:', err)
    } finally {
      loading.value = false
    }
  }

  // -------------------------------------------------------------------------
  // Part writes (each refreshes the loaded list)
  // -------------------------------------------------------------------------
  const logPart = async (payload: Partial<InventoryPart>) =>
    (await tracked(() => $fetch<PartResponse>('/api/inventory/parts', {
      method: 'POST',
      body: { ...payload, actor: getActor() }
    }), refreshLoadedParts)).part

  const bulkLogParts = async (items: Array<Partial<InventoryPart>>) =>
    (await tracked(() => $fetch<{ parts: InventoryPart[] }>('/api/inventory/parts/bulk-log', {
      method: 'POST',
      body: { items, actor: getActor() }
    }), refreshLoadedParts)).parts

  /** Uses up stock against a mandatory cost center. */
  const usePart = (partId: string, costCenter: PartUsageCostCenter, quantity: number = 1) =>
    tracked(() => $fetch<PartRecordResponse>(`/api/inventory/parts/${partId}/use`, {
      method: 'POST',
      body: { costCenter, quantity, actor: getActor() }
    }), refreshLoadedParts)

  /** Condition and operational state. */
  const updatePartCondition = async (
    partId: string,
    condition: PartLifecycleCondition,
    operationalState?: PartOperationalState
  ) =>
    (await tracked(() => $fetch<PartResponse>(`/api/inventory/parts/${partId}/patch`, {
      method: 'PATCH',
      body: { condition, operationalState, actor: getActor() }
    }), refreshLoadedParts)).part

  /** Resell price and wear depreciation. */
  const updateResellPrice = async (
    partId: string,
    params: { wearDepreciationPercentage?: number; resellPriceOverrideEur?: number }
  ) =>
    (await tracked(() => $fetch<PartResponse>(`/api/inventory/parts/${partId}/patch`, {
      method: 'PATCH',
      body: { ...params, actor: getActor() }
    }), refreshLoadedParts)).part

  /** Uses one unit of a bulk part as a serialized part (bulk to serialized conversion). */
  const serializeOnUse = (
    partId: string,
    payload: {
      machineId?: string
      machineName?: string
      serialNumber?: string
      customIdentifier?: string
      justification?: string
      costCenter?: PartUsageCostCenter
      wbsElement?: string
    }
  ) =>
    tracked(() => $fetch<PartRecordResponse & { serializedPart: InventoryPart | null }>(`/api/inventory/parts/${partId}/serialize-on-use`, {
      method: 'POST',
      body: { ...payload, actor: getActor() }
    }), refreshLoadedParts)

  /** Edits a part after intake. */
  const editPart = async (partId: string, updates: Partial<InventoryPart>) =>
    (await tracked(() => $fetch<PartResponse>(`/api/inventory/parts/${partId}/edit`, {
      method: 'PUT',
      body: { ...updates, actor: getActor() }
    }), refreshLoadedParts)).part

  /** Lifecycle state machine transition. */
  const transitionLifecycle = (
    partId: string,
    toState: 'in_machine' | 'removed_from_machine' | 'decommissioned' | 'donor' | 'scrap',
    options: {
      machineId?: string
      machineName?: string
      justification?: string
      notes?: string
    } = {}
  ) =>
    tracked(() => $fetch<PartRecordResponse>(`/api/inventory/parts/${partId}/lifecycle`, {
      method: 'POST',
      body: { toState, options, actor: getActor() }
    }), refreshLoadedParts)

  // -------------------------------------------------------------------------
  // Field Indexing (Auto-complete for manufacturer, supplier, categories, locations)
  // -------------------------------------------------------------------------
  const fetchIndexedFields = async () => {
    try {
      const res = await $fetch<{ success?: boolean } & Partial<typeof indexedFields.value>>('/api/inventory/indexing', { method: 'GET' })
      if (res && res.success) {
        indexedFields.value = {
          manufacturers: res.manufacturers || [],
          suppliers: res.suppliers || [],
          categories: res.categories || [],
          locations: res.locations || [],
          costCenters: res.costCenters || [],
          machines: res.machines || []
        }
      }
      return indexedFields.value
    } catch (err) {
      console.error('[usePartsInventory] fetchIndexedFields error:', err)
      return indexedFields.value
    }
  }

  // -------------------------------------------------------------------------
  // Asset Templates & Instances
  // -------------------------------------------------------------------------
  const fetchTemplates = async () => {
    loading.value = true
    try {
      const res = await $fetch<{ templates?: AssetTemplateDefinition[] }>('/api/inventory/templates/tree', {
        method: 'GET'
      })
      if (res && res.templates) {
        templates.value = res.templates
      }
    } catch (err) {
      console.error('[usePartsInventory] fetchTemplates error:', err)
    } finally {
      loading.value = false
    }
  }

  const createTemplate = async (template: Partial<AssetTemplateDefinition>) =>
    (await tracked(() => $fetch<TemplateResponse>('/api/inventory/templates', {
      method: 'POST',
      body: { template, actor: getActor() }
    }), fetchTemplates)).template

  const updateTemplate = async (templateId: string, updates: Partial<AssetTemplateDefinition>) =>
    (await tracked(() => $fetch<TemplateResponse>(`/api/inventory/templates/${templateId}`, {
      method: 'PATCH',
      body: { updates, actor: getActor() }
    }), fetchTemplates)).template

  const deleteTemplate = async (templateId: string) =>
    (await tracked(() => $fetch<{ success: boolean }>(`/api/inventory/templates/${templateId}`, {
      method: 'DELETE',
      body: { actor: getActor() }
    }), fetchTemplates)).success

  // -------------------------------------------------------------------------
  // Machine Spare Parts & Policies
  // -------------------------------------------------------------------------
  const fetchSpareParts = async () => {
    loading.value = true
    try {
      const res = await $fetch<{ spareParts?: MachineSparePartItem[]; reporting?: SparePartsReportingSummary | null }>('/api/inventory/spare-parts', {
        method: 'GET',
        params: { currency: activeCurrency.value }
      })
      if (res) {
        spareParts.value = res.spareParts || []
        sparePartsReport.value = res.reporting || null
      }
    } catch (err) {
      console.error('[usePartsInventory] fetchSpareParts error:', err)
    } finally {
      loading.value = false
    }
  }

  const updateSparePartPolicy = async (id: string, updates: Partial<MachineSparePartItem>) =>
    (await tracked(() => $fetch<{ sparePart: MachineSparePartItem }>('/api/inventory/spare-parts/policies', {
      method: 'POST',
      body: { id, ...updates }
    }), fetchSpareParts)).sparePart

  // -------------------------------------------------------------------------
  // Machine Document Import (ChatGPT / AI JSON / BOM)
  // -------------------------------------------------------------------------
  /** Machine document import into the backend (`dryRun: true` previews without writing). */
  const importMachineDocument = (payload: MachineDocumentImportPayload): Promise<MachineDocumentImportResult> =>
    tracked(() => $fetch<MachineDocumentImportResult>('/api/inventory/machine-import', {
      method: 'POST',
      body: payload
    }), payload.dryRun ? undefined : refreshLoadedParts)

  // -------------------------------------------------------------------------
  // Code Scan Lookup (QR / Barcode / RFID)
  // -------------------------------------------------------------------------
  const lookupCode = async (code: string): Promise<InventoryPart | null> => {
    if (!code || !code.trim()) return null
    try {
      const res = await $fetch<{ part?: InventoryPart | null }>('/api/inventory/lookup', {
        method: 'GET',
        params: { code: code.trim(), currency: activeCurrency.value }
      })
      return res.part || null
    } catch {
      return null
    }
  }

  // -------------------------------------------------------------------------
  // Audit History
  // -------------------------------------------------------------------------
  const fetchAuditLogs = async (partId?: string) => {
    loading.value = true
    try {
      const endpoint = partId ? `/api/inventory/parts/${partId}/audit` : '/api/inventory/parts/audit'
      const res = await $fetch<{ auditLog?: PartAuditRecord[] }>(endpoint, { method: 'GET' })
      if (res && res.auditLog) {
        auditLogs.value = res.auditLog
      }
    } catch (err) {
      console.error('[usePartsInventory] fetchAuditLogs error:', err)
    } finally {
      loading.value = false
    }
  }

  // -------------------------------------------------------------------------
  // Currency Formatter
  // -------------------------------------------------------------------------
  const formatCurrency = (val: number, currency: string = activeCurrency.value) => {
    if (val === undefined || val === null) return '0'
    const locale = currency === 'HUF' ? 'hu-HU' : currency === 'USD' ? 'en-US' : 'de-DE'
    return new Intl.NumberFormat(locale, { maximumFractionDigits: 0 }).format(val)
  }

  return {
    parts,
    selectedPart,
    templates,
    spareParts,
    sparePartsReport,
    auditLogs,
    loading,
    activeCurrency,
    kpis,
    indexedFields,
    canUsePart,
    canLogPart,
    canManageInventory,
    fetchParts,
    logPart,
    bulkLogParts,
    usePart,
    serializeOnUse,
    editPart,
    transitionLifecycle,
    fetchIndexedFields,
    updatePartCondition,
    updateResellPrice,
    fetchTemplates,
    createTemplate,
    updateTemplate,
    deleteTemplate,
    fetchSpareParts,
    updateSparePartPolicy,
    importMachineDocument,
    lookupCode,
    fetchAuditLogs,
    formatCurrency
  }
}
