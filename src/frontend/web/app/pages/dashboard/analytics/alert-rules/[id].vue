<script setup lang="ts">
/**
 * One alert rule on its own page: /dashboard/analytics/alert-rules/<id>.
 * The definition (what is watched, the condition, severity, cooldown, scope) and the alerts the
 * rule raised, newest first, with acknowledge. Rules are evaluated by the backend; new alerts
 * arrive live through the hub (`useAlertRules`).
 *
 * The alert list is the rule's own: `GET /api/v1/alerts?ruleId=<id>` filters by rule before the
 * limit, so the page shows this rule's latest alerts (up to 200) however busy the other rules are,
 * and says when older ones exist beyond that. Alerts the hub delivers for this rule are added live.
 */
import { enumLabel } from '~/utils/enumLabels'
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Bell, Pencil, RefreshCw, Trash2 } from 'lucide-vue-next'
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
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { ALERT_PAGE, useAlertRules } from '~/composables/useAlertRules'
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

const router = useRouter()
const { rules, alerts, loadError, refresh: reloadRules, fetchRuleAlerts, toggleRule, deleteRule, acknowledgeAlert } = useAlertRules()
const { canManageEndpoints } = useRbacPermission()
const rule = computed<AlertRule | null>(() => rules.value.find(r => r.id === ruleRef.value) ?? null)
const { showSkeleton, track } = useInitialLoad(() => !!rule.value)

usePageBreadcrumb(() => rule.value?.name ?? '', { title: () => (rule.value ? `${rule.value.name} · Alert rules` : 'Alert rules') })

const SEVERITY_TONE: Record<string, StatusTone> = { Critical: 'bad', Warning: 'warn', Info: 'info' }
const words = (value: unknown) => enumLabel(value, '')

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
    { key: 'metric', label: 'Metric key', value: r.conditionType === 'MetricThreshold' ? r.metricKey : '', mono: true },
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
    { key: 'last', label: 'Last raised', value: alertsError.value ? '' : (raised.value[0] ? formatDateTime(raised.value[0].triggeredAt) : 'Never') },
    { key: 'organisation', label: 'Organisation', value: r.organizationId === null ? 'Every organisation' : (r.organizationId || '') },
    { key: 'category', label: 'Category', value: words(r.category) },
    { key: 'id', label: 'Record id', value: r.id, mono: true }
  ]
})

// ── Alerts the rule raised ──────────────────────────────────────────────────
// Asked for by rule (`?ruleId=`). The shared list (latest alerts of all rules, kept current by the hub
// and by acknowledging) supplies what arrived since and the newer state of an alert both lists hold.
const ruleAlerts = ref<AlertEvent[]>([])
const alertsError = ref('')
/** True when the request came back full: the rule may have older alerts than the ones listed. */
const reachedLimit = ref(false)
async function loadRuleAlerts() {
  const id = ruleRef.value
  if (!id) return
  try {
    const rows = await fetchRuleAlerts(id)
    if (id !== ruleRef.value) return
    ruleAlerts.value = rows
    reachedLimit.value = rows.length >= ALERT_PAGE
    alertsError.value = ''
  } catch (caught) {
    if (id !== ruleRef.value) return
    ruleAlerts.value = []
    alertsError.value = fetchErrorMessage(caught, 'The alerts of this rule could not be loaded.')
  }
}
const raised = computed(() => {
  const shared = new Map(alerts.value.filter(a => a.ruleId === ruleRef.value).map(a => [a.id, a]))
  const own = ruleAlerts.value.map((a) => {
    const live = shared.get(a.id)
    shared.delete(a.id)
    // Acknowledging updates the shared copy; an acknowledgement is never undone.
    return live && live.status !== 'active' ? live : a
  })
  return [...shared.values(), ...own].sort((a, b) => Date.parse(b.triggeredAt) - Date.parse(a.triggeredAt))
})
const alertsDescription = computed(() => reachedLimit.value
  ? `The latest ${ALERT_PAGE} alerts this rule raised; older ones, if it has any, are not listed here. New alerts appear live.`
  : 'Every alert this rule raised, newest first. New alerts appear live.')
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
    // An alert older than the shared list is only in this page's own: read its new state from the backend.
    if (!alerts.value.some(a => a.id === alert.id)) await loadRuleAlerts()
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
  const { name, enabled } = rule.value
  try {
    await toggleRule(rule.value.id)
    toast.success(enabled ? `Rule "${name}" disabled.` : `Rule "${name}" enabled.`)
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, 'The rule could not be changed.'))
  } finally {
    toggling.value = false
  }
}

// Edit opens the rule dialog of the Rules & Alerts tab, filled with this rule (one form for new and edit).
const editLink = computed(() => ({ path: '/dashboard/analytics', query: { tab: 'rules-alerts', editRule: ruleRef.value } }))

const deleteOpen = ref(false)
const deleteTitle = computed(() => `Delete rule "${rule.value?.name ?? ''}"?`)
const deleting = ref(false)
async function confirmDelete() {
  if (!rule.value) return
  const { id, name } = rule.value
  deleting.value = true
  try {
    await deleteRule(id)
    deleteOpen.value = false
    toast.success(`Rule "${name}" deleted.`)
    await router.push('/dashboard/analytics?tab=rules-alerts')
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, 'The rule could not be deleted.'))
  } finally {
    deleting.value = false
  }
}

const refreshing = ref(false)
async function refresh() {
  refreshing.value = true
  try { await reload() } finally { refreshing.value = false }
}
/** Rules first: an alert is worded with its rule's metric and unit. */
async function reload() {
  await reloadRules()
  await loadRuleAlerts()
}
watch(ruleRef, (id, previous) => {
  if (id === previous) return
  ruleAlerts.value = []
  reachedLimit.value = false
  void loadRuleAlerts()
})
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
            <span>Rule enabled</span>
          </label>
          <NuxtLink v-if="canManageEndpoints" :to="editLink" data-action="edit-rule">
            <Button size="sm" variant="outline" class="h-8 gap-1.5"><Pencil class="size-3.5" />Edit</Button>
          </NuxtLink>
          <Button
            v-if="canManageEndpoints"
            size="sm"
            variant="outline"
            class="h-8 gap-1.5 text-destructive"
            data-action="delete-rule"
            :aria-label="`Delete rule ${rule.name}`"
            @click="deleteOpen = true"
          >
            <Trash2 class="size-3.5" />Delete
          </Button>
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
          :description="alertsDescription"
          flush
          data-testid="alert-rule-alerts"
        >
          <p v-if="alertsError && !raised.length" class="px-4 py-6 text-sm text-muted-foreground" role="alert" data-testid="alert-rule-alerts-error">{{ alertsError }}</p>
          <EmptyState
            v-else-if="!raised.length"
            compact
            :icon="Bell"
            title="This rule has not raised an alert."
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
            <p class="text-xs text-muted-foreground" data-testid="alert-rule-total">{{ reachedLimit ? `${raised.length} listed (the latest; older ones are not counted)` : `${raised.length} raised in all` }}</p>
          </PageSection>
        </template>
      </DetailLayout>
      <ConfirmActionDialog
        v-model:open="deleteOpen"
        :busy="deleting"
        :title="deleteTitle"
        description="The rule stops raising alerts. This cannot be undone."
        confirm-label="Delete rule"
        @confirm="confirmDelete"
      />
    </div>
  </div>
</template>
