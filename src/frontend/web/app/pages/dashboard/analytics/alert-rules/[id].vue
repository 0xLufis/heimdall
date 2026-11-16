<script setup lang="ts">
/**
 * One alert rule on its own page: /dashboard/analytics/alert-rules/<id>.
 * The definition (what is watched, the condition, severity, cooldown, scope) and the alerts the
 * rule raised, newest first, with acknowledge. Rules are evaluated by the backend; new alerts
 * arrive live through the hub (`useAlertRules`).
 *
 * The alert list is the rule's share of the latest alerts the backend returns (200 across all
 * rules): the page says so instead of presenting it as the rule's whole history.
 */
import { computed, onMounted, ref } from 'vue'
import { useRoute } from 'vue-router'
import { Bell, RefreshCw } from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Button } from '~/components/ui/button'
import { Switch } from '~/components/ui/switch'
import PageHeader from '~/components/common/PageHeader.vue'
import PageSection from '~/components/common/PageSection.vue'
import PageState from '~/components/common/PageState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge, { type StatusTone } from '~/components/common/StatusBadge.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { useAlertRules } from '~/composables/useAlertRules'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { buildEntityLink } from '~/utils/entityLinks'
import { fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import type { AlertEvent, AlertRule } from '~/types/alertRules'
import type { TableSort } from '~/utils/dataTable'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const ruleRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const { rules, alerts, loadError, refresh: reload, toggleRule, acknowledgeAlert } = useAlertRules()
const { canManageEndpoints } = useRbacPermission()
const rule = computed<AlertRule | null>(() => rules.value.find(r => r.id === ruleRef.value) ?? null)
const { showSkeleton, track } = useInitialLoad(() => !!rule.value)

usePageBreadcrumb(() => rule.value?.name ?? '', { title: () => (rule.value ? `${rule.value.name} · Alert rules` : 'Alert rules') })
usePageBreadcrumb('Alert rules', { path: '/dashboard/analytics/alert-rules' })

const SEVERITY_TONE: Record<string, StatusTone> = { Critical: 'bad', Warning: 'warn', Info: 'info' }
const words = (value: unknown) => String(value ?? '').replace(/([a-z])([A-Z])/g, '$1 $2')

/** What makes the rule fire, in one sentence. */
const conditionText = computed(() => {
  const r = rule.value
  if (!r) return ''
  if (r.conditionType === 'TelemetryStale') return `No telemetry for ${r.staleAfterSeconds ?? r.threshold} seconds`
  if (r.conditionType === 'OpenTickets') return `${r.openTicketThreshold ?? r.threshold} or more open ${r.ticketPriority ? `${r.ticketPriority} ` : ''}tickets`
  return `${r.metricLabel || r.metricKey} ${r.condition} ${r.threshold}${r.unit ? ` ${r.unit}` : ''}`
})

const definition = computed<PropertyItem[]>(() => {
  const r = rule.value
  if (!r) return []
  return [
    { key: 'condition', label: 'Fires when', value: conditionText.value },
    { key: 'kind', label: 'Kind', value: words(r.conditionType), hint: r.conditionType === 'MetricThreshold' ? 'checked when telemetry is ingested' : 'checked by the alert sweep' },
    { key: 'metric', label: 'Metric', value: r.conditionType === 'MetricThreshold' ? r.metricKey : '', mono: true },
    { key: 'scope', label: 'Watches', value: r.targetType === 'all' ? 'Every station' : (r.targetName || r.targetId || ''), to: r.targetType === 'machine' && r.targetId ? buildEntityLink('machine', r.targetId) : null },
    { key: 'severity', label: 'Severity', value: r.severity },
    { key: 'cooldown', label: 'Cooldown', value: `${r.cooldownMinutes} min`, hint: 'no second alert for the same station within it' }
  ]
})
const facts = computed<PropertyItem[]>(() => {
  const r = rule.value
  if (!r) return []
  return [
    { key: 'state', label: 'State', value: r.enabled ? 'Enabled' : 'Disabled' },
    { key: 'last', label: 'Last raised', value: r.lastTriggeredAt ? formatDateTime(r.lastTriggeredAt) : 'Not among the latest alerts' },
    { key: 'organisation', label: 'Organisation', value: r.organizationId === null ? 'Every organisation' : (r.organizationId || '') },
    { key: 'category', label: 'Category', value: words(r.category) },
    { key: 'id', label: 'Record id', value: r.id, mono: true }
  ]
})

// ── Alerts the rule raised (among the latest the backend returns) ───────────
const raised = computed(() => alerts.value.filter(a => a.ruleId === ruleRef.value))
const activeCount = computed(() => raised.value.filter(a => a.status === 'active').length)
const sort = ref<TableSort | null>({ key: 'triggeredAt', dir: 'desc' })
const columns: DataTableColumn<AlertEvent>[] = [
  { key: 'triggeredAt', label: 'Raised', sortable: true, sortValue: a => Date.parse(a.triggeredAt), class: 'whitespace-nowrap' },
  { key: 'targetName', label: 'Station', sortable: true },
  { key: 'measuredValue', label: 'Measured', sortable: true, align: 'right', class: 'whitespace-nowrap' },
  { key: 'status', label: 'State', sortable: true },
  { key: 'actions', label: '', align: 'right' }
]
const measured = (a: AlertEvent) => (a.measuredValue === null || a.measuredValue === undefined ? '' : `${a.measuredValue}${a.unit ? ` ${a.unit}` : ''}`)

const busy = ref('')
async function acknowledge(alert: AlertEvent) {
  busy.value = alert.id
  try {
    await acknowledgeAlert(alert.id)
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, 'The alert could not be acknowledged.'))
  } finally {
    busy.value = ''
  }
}
const toggling = ref(false)
async function toggle() {
  if (!rule.value) return
  toggling.value = true
  try {
    await toggleRule(rule.value.id)
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, 'The rule could not be changed.'))
  } finally {
    toggling.value = false
  }
}

const refreshing = ref(false)
async function refresh() {
  refreshing.value = true
  try { await reload() } finally { refreshing.value = false }
}
onMounted(() => { void track(reload()) })
</script>

<template>
  <div class="pb-12" data-testid="alert-rule-page">
    <SkeletonPage v-if="showSkeleton" variant="detail" label="Loading the alert rule…" />
    <PageState
      v-else-if="loadError && !rule"
      :kind="/401|403|forbidden|unauthor/i.test(loadError) ? 'forbidden' : 'error'"
      entity="alert rule" :message="loadError" back-to="/dashboard/analytics?tab=rules-alerts" back-label="Rules &amp; Alerts" @retry="refresh"
    />
    <PageState v-else-if="!rule" kind="not-found" entity="alert rule" :reference="ruleRef" back-to="/dashboard/analytics?tab=rules-alerts" back-label="Rules &amp; Alerts" />

    <div v-else class="space-y-6">
      <PageHeader :title="rule.name" :icon="Bell" back-to="/dashboard/analytics?tab=rules-alerts" back-label="Rules &amp; Alerts" test-id="alert-rule-title">
        <template #status>
          <StatusBadge :tone="rule.enabled ? 'ok' : 'neutral'" :label="rule.enabled ? 'Enabled' : 'Disabled'" data-testid="alert-rule-state" />
          <StatusBadge :tone="SEVERITY_TONE[rule.severity] ?? 'neutral'" :label="rule.severity" />
        </template>
        <template #meta>
          <span>{{ conditionText }}</span>
          <span v-if="rule.description">{{ rule.description }}</span>
        </template>
        <template #actions>
          <label class="flex items-center gap-2 text-[13px] text-foreground" :title="canManageEndpoints ? '' : RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT">
            <Switch :model-value="rule.enabled" :disabled="!canManageEndpoints || toggling" aria-label="Rule enabled" data-testid="alert-rule-toggle" @update:model-value="toggle" />
            <span>Enabled</span>
          </label>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
          </Button>
        </template>
      </PageHeader>

      <DetailLayout>
        <PageSection title="Definition" data-testid="alert-rule-definition">
          <PropertyList :items="definition" hide-empty />
        </PageSection>

        <PageSection
          title="Alerts raised"
          :count="raised.length"
          description="This rule's alerts among the latest 200 alerts of all rules; older ones are not listed here. New alerts appear live."
          flush
          data-testid="alert-rule-alerts"
        >
          <EmptyState
            v-if="!raised.length"
            compact
            :icon="Bell"
            title="None of the latest alerts came from this rule."
            :description="rule.enabled ? 'It raises one when its condition is met.' : 'The rule is disabled: it raises nothing.'"
          />
          <DataTable v-else v-model:sort="sort" :columns="columns" :rows="raised" caption="Alerts raised by this rule">
            <template #head-actions><span class="sr-only">Actions</span></template>
            <template #cell-triggeredAt="{ row }">
              <span class="tabular-nums">{{ formatDateTime(row.triggeredAt) }}</span>
              <span v-if="row.message" class="block text-xs text-muted-foreground [overflow-wrap:anywhere]">{{ row.message }}</span>
            </template>
            <template #cell-targetName="{ row }"><EntityLink kind="machine" :id="row.targetId" :label="row.targetName || row.targetId" plain /></template>
            <template #cell-measuredValue="{ row }">
              <span v-if="measured(row)" class="tabular-nums">{{ measured(row) }}</span>
              <span v-else class="text-muted-foreground">—</span>
            </template>
            <template #cell-status="{ row }">
              <StatusBadge plain :tone="row.status === 'active' ? 'bad' : 'neutral'" :label="row.status === 'active' ? 'Active' : 'Acknowledged'" />
              <span v-if="row.acknowledgedBy" class="block text-xs text-muted-foreground">by {{ row.acknowledgedBy }}<template v-if="row.acknowledgedAt"> · {{ formatDateTime(row.acknowledgedAt) }}</template></span>
            </template>
            <template #cell-actions="{ row }">
              <Button v-if="row.status === 'active'" size="sm" variant="outline" class="h-7 px-2.5 text-xs" :disabled="busy === row.id" data-action="acknowledge" @click.stop="acknowledge(row)">Acknowledge</Button>
            </template>
          </DataTable>
        </PageSection>

        <template #rail>
          <PageSection title="Rule" plain :level="3">
            <PropertyList :items="facts" hide-empty dense data-testid="alert-rule-facts" />
          </PageSection>
          <PageSection title="Now" plain :level="3">
            <p class="text-[13px] text-foreground tabular-nums" data-testid="alert-rule-active">{{ activeCount }} active {{ activeCount === 1 ? 'alert' : 'alerts' }}</p>
            <p class="text-xs text-muted-foreground">{{ raised.length }} among the latest alerts</p>
          </PageSection>
        </template>
      </DetailLayout>
    </div>
  </div>
</template>
