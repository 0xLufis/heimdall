import type { AlertConditionType, AlertEvent, AlertRule, AlertSeverity, RuleCategory, RuleOperator, TelemetryMetricSample } from '~/types/alertRules'

/**
 * Mapping between the backend alert API (`AlertRule`, `AlertEvent`, hub `AlertRaisedBroadcastDto`;
 * string enums) and the UI's alert types, plus a side-effect-free preview of which rules a sample
 * would trip (the backend is the only evaluator).
 */

const OPERATORS: Record<string, RuleOperator> = {
  GreaterThan: '>', GreaterOrEqual: '>=', LessThan: '<', LessOrEqual: '<=', Equal: '==', NotEqual: '!='
}
const COMPARISONS: Record<RuleOperator, string> = {
  '>': 'GreaterThan', '>=': 'GreaterOrEqual', '<': 'LessThan', '<=': 'LessOrEqual', '==': 'Equal', '!=': 'NotEqual'
}
const CONDITION_TYPES: AlertConditionType[] = ['MetricThreshold', 'TelemetryStale', 'OpenTickets']
const SEVERITIES: AlertSeverity[] = ['Info', 'Warning', 'Critical']

/** `GreaterThan` (or the enum number 1..6) → `>`. */
export function operatorOf(comparison: unknown): RuleOperator {
  if (typeof comparison === 'number') return Object.values(OPERATORS)[comparison - 1] ?? '>'
  return OPERATORS[String(comparison)] ?? '>'
}

export function comparisonOf(operator: RuleOperator): string {
  return COMPARISONS[operator] ?? 'GreaterThan'
}

function enumName<T extends string>(value: unknown, names: readonly T[], fallback: T): T {
  if (typeof value === 'number') return names[value - 1] ?? fallback
  return (names as readonly string[]).includes(String(value)) ? value as T : fallback
}

export const conditionTypeOf = (v: unknown) => enumName(v, CONDITION_TYPES, 'MetricThreshold')
export const severityOf = (v: unknown) => enumName(v, SEVERITIES, 'Warning')

/** Display grouping from the metric key (the backend has no category). */
export function categoryOf(conditionType: AlertConditionType, metricKey = ''): RuleCategory {
  if (conditionType === 'TelemetryStale') return 'staleness'
  if (conditionType === 'OpenTickets') return 'tickets'
  const k = metricKey.toLowerCase()
  if (/temp|thermal|_c$/.test(k)) return 'thermal'
  if (/vib/.test(k)) return 'vibration'
  if (/jitter|cycle/.test(k)) return 'jitter'
  if (/press|pneu|bar/.test(k)) return 'pneumatics'
  if (/fieldbus|crc|ethercat|profinet/.test(k)) return 'fieldbus'
  if (/oee|scrap|quality|yield|reject/.test(k)) return 'quality'
  return 'resources'
}

/** A metric label from the catalogue, else the key. */
type MetricInfo = { label?: string; unit?: string }

export function fromBackendRule(raw: any, metrics: Record<string, MetricInfo> = {}, stationNames: Record<string, string> = {}): AlertRule {
  const conditionType = conditionTypeOf(raw?.conditionType)
  const metricKey = String(raw?.metric ?? '')
  const machineId = raw?.machineId ? String(raw.machineId) : undefined
  return {
    id: String(raw?.id ?? ''),
    name: String(raw?.name ?? ''),
    description: String(raw?.description ?? ''),
    conditionType,
    category: categoryOf(conditionType, metricKey),
    targetType: machineId ? 'machine' : 'all',
    targetId: machineId,
    targetName: machineId ? stationNames[machineId] ?? machineId : undefined,
    metricKey,
    metricLabel: conditionType === 'MetricThreshold' ? metrics[metricKey]?.label || metricKey : conditionType === 'TelemetryStale' ? 'Telemetry silence' : 'Open tickets',
    condition: conditionType === 'MetricThreshold' ? operatorOf(raw?.comparison) : '>=',
    threshold: conditionType === 'TelemetryStale' ? Number(raw?.staleAfterSeconds ?? 0)
      : conditionType === 'OpenTickets' ? Number(raw?.openTicketThreshold ?? 0)
        : Number(raw?.threshold ?? 0),
    unit: conditionType === 'TelemetryStale' ? 's' : conditionType === 'OpenTickets' ? 'tickets' : metrics[metricKey]?.unit ?? '',
    staleAfterSeconds: raw?.staleAfterSeconds ?? undefined,
    openTicketThreshold: raw?.openTicketThreshold ?? undefined,
    ticketPriority: raw?.ticketPriority ?? undefined,
    severity: severityOf(raw?.severity),
    enabled: raw?.isEnabled !== false,
    cooldownMinutes: Math.round(Number(raw?.cooldownSeconds ?? 300) / 60),
    organizationId: raw?.organizationId ?? null,
    triggerCount: 0
  }
}

/** Body of `POST/PUT /api/v1/alert-rules` (`AlertRuleWriteDto`). */
export function toBackendRule(rule: Pick<AlertRule, 'name' | 'description' | 'enabled' | 'conditionType' | 'targetId' | 'metricKey' | 'condition' | 'threshold' | 'severity' | 'cooldownMinutes'> & Partial<Pick<AlertRule, 'staleAfterSeconds' | 'openTicketThreshold' | 'ticketPriority' | 'organizationId'>>) {
  const body: Record<string, unknown> = {
    name: rule.name.trim(),
    description: rule.description?.trim() || null,
    isEnabled: rule.enabled,
    conditionType: rule.conditionType,
    machineId: rule.targetId || null,
    severity: rule.severity,
    cooldownSeconds: Math.max(10, Math.round(Number(rule.cooldownMinutes || 5) * 60))
  }
  if (rule.conditionType === 'MetricThreshold') {
    body.metric = rule.metricKey
    body.comparison = comparisonOf(rule.condition)
    body.threshold = Number(rule.threshold)
  } else if (rule.conditionType === 'TelemetryStale') {
    body.staleAfterSeconds = Math.round(Number(rule.staleAfterSeconds ?? rule.threshold))
  } else {
    body.openTicketThreshold = Math.round(Number(rule.openTicketThreshold ?? rule.threshold))
    body.ticketPriority = rule.ticketPriority || null
  }
  if (rule.organizationId !== undefined) body.organizationId = rule.organizationId
  return body
}

/** A backend `AlertEvent` or hub `AlertRaisedBroadcastDto` (stationId, alertId) as a UI alert. */
export function fromBackendAlert(raw: any, rules: AlertRule[] = [], stationNames: Record<string, string> = {}): AlertEvent {
  const ruleId = String(raw?.ruleId ?? '')
  const rule = rules.find(r => r.id === ruleId)
  const conditionType = conditionTypeOf(raw?.conditionType)
  const stationId = String(raw?.machineId ?? raw?.stationId ?? '')
  return {
    id: String(raw?.id ?? raw?.alertId ?? ''),
    ruleId,
    ruleName: String(raw?.ruleName ?? rule?.name ?? ''),
    conditionType,
    category: rule?.category ?? categoryOf(conditionType, rule?.metricKey),
    severity: severityOf(raw?.severity),
    targetId: stationId,
    targetName: stationNames[stationId] ?? stationId,
    message: String(raw?.message ?? ''),
    metricKey: rule?.metricKey ?? '',
    metricLabel: rule?.metricLabel ?? '',
    measuredValue: typeof raw?.observedValue === 'number' ? Math.round(raw.observedValue * 100) / 100 : null,
    threshold: typeof raw?.threshold === 'number' ? raw.threshold : null,
    unit: rule?.unit ?? '',
    condition: rule?.condition ?? '>',
    triggeredAt: String(raw?.triggeredAt ?? new Date().toISOString()),
    status: raw?.acknowledgedAt ? 'acknowledged' : 'active',
    acknowledgedAt: raw?.acknowledgedAt ?? undefined,
    acknowledgedBy: raw?.acknowledgedBy ?? undefined
  }
}

/** Rules with their trigger count and last trigger from the loaded alerts. */
export function withTriggerStats(rules: AlertRule[], alerts: AlertEvent[]): AlertRule[] {
  return rules.map((r) => {
    const own = alerts.filter(a => a.ruleId === r.id)
    return { ...r, triggerCount: own.length, lastTriggeredAt: own[0]?.triggeredAt }
  })
}

function compare(value: number, op: RuleOperator, threshold: number): boolean {
  switch (op) {
    case '>': return value > threshold
    case '>=': return value >= threshold
    case '<': return value < threshold
    case '<=': return value <= threshold
    case '==': return Math.abs(value - threshold) < 1e-4
    case '!=': return Math.abs(value - threshold) >= 1e-4
  }
}

/**
 * Which enabled metric rules a sample would trip, as the backend compares them. A preview only:
 * nothing is stored, no alert or ticket is raised (cooldowns are the backend's).
 */
export function previewRuleMatches(rules: AlertRule[], sample: TelemetryMetricSample): AlertRule[] {
  return rules.filter(r =>
    r.enabled &&
    r.conditionType === 'MetricThreshold' &&
    (r.targetType === 'all' || r.targetId === sample.targetId) &&
    typeof sample.metrics[r.metricKey] === 'number' &&
    compare(sample.metrics[r.metricKey]!, r.condition, r.threshold))
}
