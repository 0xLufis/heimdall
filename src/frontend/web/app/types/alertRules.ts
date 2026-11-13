/**
 * Alert rules and raised alerts as the UI shows them. Rules are stored and evaluated by the backend
 * (`/api/v1/alert-rules`: metric thresholds on ingestion, stale telemetry and open tickets by the
 * alert sweep); raised alerts come from `/api/v1/alerts` and live through the hub's `AlertRaised`.
 * The mapping to and from the backend shapes lives in `app/utils/alertRules.ts`.
 */

export type RuleCategory =
  | 'thermal'
  | 'vibration'
  | 'jitter'
  | 'resources'
  | 'fieldbus'
  | 'pneumatics'
  | 'quality'
  | 'staleness'
  | 'tickets'

export type RuleOperator = '>' | '>=' | '<' | '<=' | '==' | '!='

/** Backend `AlertSeverity`. */
export type AlertSeverity = 'Info' | 'Warning' | 'Critical'

/** Backend `AlertConditionType`. */
export type AlertConditionType = 'MetricThreshold' | 'TelemetryStale' | 'OpenTickets'

export type AlertStatus = 'active' | 'acknowledged'

export interface AlertRule {
  id: string
  name: string
  description: string
  conditionType: AlertConditionType
  /** Derived from the metric key (display grouping only). */
  category: RuleCategory
  targetType: 'all' | 'machine'
  /** Station GUID when the rule watches one station. */
  targetId?: string
  targetName?: string
  metricKey: string
  metricLabel: string
  condition: RuleOperator
  threshold: number
  unit: string
  /** TelemetryStale: seconds of silence. */
  staleAfterSeconds?: number
  /** OpenTickets: open tickets at or above which the rule fires. */
  openTicketThreshold?: number
  /** OpenTickets: count only this priority. */
  ticketPriority?: string
  severity: AlertSeverity
  enabled: boolean
  cooldownMinutes: number
  /** Null: every organisation (platform administrators only). */
  organizationId?: string | null
  /** Alerts of this rule in the loaded alert page. */
  triggerCount: number
  lastTriggeredAt?: string
}

export interface AlertEvent {
  id: string
  ruleId: string
  ruleName: string
  conditionType: AlertConditionType
  category: RuleCategory
  severity: AlertSeverity
  /** Station GUID. */
  targetId: string
  targetName: string
  message: string
  metricKey: string
  metricLabel: string
  measuredValue: number | null
  threshold: number | null
  unit: string
  condition: RuleOperator
  triggeredAt: string
  status: AlertStatus
  acknowledgedAt?: string
  acknowledgedBy?: string
}

export interface TelemetryMetricSample {
  targetId: string
  targetName: string
  targetType: 'machine' | 'controller'
  metrics: Record<string, number>
  timestamp?: string
}
