import { apiV1 } from '~/utils/apiV1'
import { ref, computed } from 'vue'
import type { AlertRule, AlertEvent, TelemetryMetricSample } from '~/types/alertRules'
import { getMaintenanceService } from '~/services/maintenance'
import { fromBackendAlert, fromBackendRule, previewRuleMatches, toBackendRule, withTriggerStats } from '~/utils/alertRules'
import { asFetchError } from '~/utils/fetchError'
import { useTelemetryMetrics } from '~/composables/useTelemetryMetrics'

/**
 * Alert rules and raised alerts from the backend (`/api/v1/alert-rules`, `/api/v1/alerts`, called
 * directly on the web origin). The backend evaluates the rules (metric thresholds on ingestion, stale telemetry
 * and open tickets in its sweep) and pushes new alerts as the hub's `AlertRaised`, which this
 * composable prepends. Nothing is evaluated or stored in the browser.
 *
 * State is module-level on purpose: the analytics and telemetry pages share one rule list and one
 * hub subscription.
 */

const RULES_URL = '/api/v1/alert-rules'
const ALERTS_URL = '/api/v1/alerts'
/** Most alerts one request returns: the latest of all rules, or (with `ruleId`) the latest of one rule. */
export const ALERT_PAGE = 200

const rawRules = ref<AlertRule[]>([])
const alerts = ref<AlertEvent[]>([])
const stationNames = ref<Record<string, string>>({})
const isLoading = ref(false)
const isEvaluating = ref(false)
const loadError = ref('')
const lastEvaluationTime = ref<string>(new Date().toISOString())
let loaded = false
let unsubscribeHub: (() => void) | null = null

// One name per metric: a threshold rule shows the telemetry metric catalogue's display name and unit (the name the
// rule dialog offers), on the rule card, the rule page and the alerts alike. Before, the card showed whatever label the
// dialog had at creation and the rule page the raw key. The key stays the fallback for a metric not in the catalogue.
const { metrics: metricCatalogue } = useTelemetryMetrics()
const rules = computed(() => {
  const byKey = new Map(metricCatalogue.value.map(m => [m.key, m]))
  const named = rawRules.value.map((r) => {
    if (r.conditionType !== 'MetricThreshold') return r
    const m = byKey.get(r.metricKey)
    return m ? { ...r, metricLabel: m.name, unit: m.unit || r.unit } : { ...r, metricLabel: r.metricKey }
  })
  return withTriggerStats(named, alerts.value)
})

async function loadStationNames() {
  try {
    const machines = await $fetch<Array<{ id: string; name?: string; displayName?: string; customIdentifier?: string }>>('/api/machines')
    stationNames.value = Object.fromEntries((machines || []).map(m => [m.id, m.displayName || m.customIdentifier || m.name || m.id]))
  } catch {
    // Names are cosmetic: alerts then show the station id.
  }
}

/** Loads rules and the latest alerts; subscribes to `AlertRaised` once. */
async function refresh() {
  isLoading.value = true
  loadError.value = ''
  try {
    const [ruleRows, alertRows] = await Promise.all([
      apiV1<unknown[]>(RULES_URL),
      apiV1<unknown[]>(ALERTS_URL, { query: { limit: ALERT_PAGE } }),
      Object.keys(stationNames.value).length ? Promise.resolve() : loadStationNames()
    ])
    rawRules.value = (ruleRows || []).map(r => fromBackendRule(r, {}, stationNames.value))
    alerts.value = (alertRows || []).map(a => fromBackendAlert(a, rawRules.value, stationNames.value))
    loaded = true
  } catch (caught) {
    const err = asFetchError(caught)
    loadError.value = err?.data?.message || err?.statusMessage || 'Alert rules could not be loaded from the backend.'
  } finally {
    isLoading.value = false
  }
  subscribeToHub()
}

function subscribeToHub() {
  if (unsubscribeHub || typeof window === 'undefined') return
  try {
    unsubscribeHub = getMaintenanceService().subscribeToEvents((event) => {
      if (event.type !== 'AlertRaised' || !event.alert) return
      const alert = fromBackendAlert(event.alert, rawRules.value, stationNames.value)
      if (!alerts.value.some(a => a.id === alert.id)) alerts.value = [alert, ...alerts.value].slice(0, ALERT_PAGE)
      lastEvaluationTime.value = alert.triggeredAt
    })
  } catch {
    // No hub (tests / SSR): the list still refreshes on demand.
  }
}

/**
 * The latest alerts one rule raised, newest first (`GET /api/v1/alerts?ruleId=`: the backend filters by
 * rule before it applies the limit, so this is the rule's own history, not its share of everyone's).
 */
async function fetchRuleAlerts(ruleId: string): Promise<AlertEvent[]> {
  const rows = await apiV1<unknown[]>(ALERTS_URL, { query: { ruleId, limit: ALERT_PAGE } })
  return (rows || []).map(a => fromBackendAlert(a, rawRules.value, stationNames.value))
}

export const useAlertRules = () => {
  if (!loaded && !isLoading.value && typeof window !== 'undefined') void refresh()

  const activeAlertsCount = computed(() => alerts.value.filter(a => a.status === 'active').length)
  const criticalAlertsCount = computed(() => alerts.value.filter(a => a.status === 'active' && a.severity === 'Critical').length)
  const enabledRulesCount = computed(() => rawRules.value.filter(r => r.enabled).length)

  const acknowledgeAlert = async (alertId: string) => {
    const saved = await apiV1<unknown>(`${ALERTS_URL}/${encodeURIComponent(alertId)}/acknowledge`, { method: 'POST' })
    const updated = fromBackendAlert(saved, rawRules.value, stationNames.value)
    alerts.value = alerts.value.map(a => (a.id === alertId ? updated : a))
  }

  const saveRule = async (rule: AlertRule) => {
    const saved = await apiV1<unknown>(`${RULES_URL}/${encodeURIComponent(rule.id)}`, { method: 'PUT', body: toBackendRule(rule) })
    const mapped = fromBackendRule(saved, {}, stationNames.value)
    rawRules.value = rawRules.value.map(r => (r.id === rule.id ? { ...mapped, metricLabel: rule.metricLabel, unit: rule.unit } : r))
    return mapped
  }

  const toggleRule = async (ruleId: string) => {
    const rule = rawRules.value.find(r => r.id === ruleId)
    if (rule) await saveRule({ ...rule, enabled: !rule.enabled })
  }

  const updateRule = (updated: AlertRule) => saveRule(updated)

  const addRule = async (input: Omit<AlertRule, 'id' | 'triggerCount' | 'category'>) => {
    const saved = await apiV1<unknown>(RULES_URL, { method: 'POST', body: toBackendRule(input) })
    const mapped = { ...fromBackendRule(saved, {}, stationNames.value), metricLabel: input.metricLabel, unit: input.unit }
    rawRules.value = [...rawRules.value, mapped].sort((a, b) => a.name.localeCompare(b.name))
    return mapped
  }

  const deleteRule = async (ruleId: string) => {
    await apiV1(`${RULES_URL}/${encodeURIComponent(ruleId)}`, { method: 'DELETE' })
    rawRules.value = rawRules.value.filter(r => r.id !== ruleId)
  }

  /** Which rules a sample would trip (preview only; the backend evaluates real telemetry). */
  const previewTelemetry = (sample: TelemetryMetricSample) => {
    isEvaluating.value = true
    try {
      return previewRuleMatches(rawRules.value, sample)
    } finally {
      isEvaluating.value = false
    }
  }

  return {
    rules,
    alerts,
    isLoading,
    isEvaluating,
    loadError,
    lastEvaluationTime,
    activeAlertsCount,
    criticalAlertsCount,
    enabledRulesCount,
    refresh,
    fetchRuleAlerts,
    previewTelemetry,
    acknowledgeAlert,
    toggleRule,
    updateRule,
    addRule,
    deleteRule
  }
}
