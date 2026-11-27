<script setup lang="ts">
/**
 * One ticket template (error definition) on its own page: /dashboard/tickets/templates/<id | error code>.
 * What the definition says (code, number, category, descriptions, tags), where it applies (machine
 * types, technologies, machine groups), the PLC state it is raised from, and its version history:
 * the immutable snapshots the backend records whenever the number, name or content changes.
 *
 * Data: `/api/tickets/templates` (the catalogue the caller may see) and
 * `/api/tickets/templates/<id>/versions`. Editing stays in the catalogue (`?edit=<id>`).
 */
import { apiV1 } from '~/utils/apiV1'
import { useAppI18n } from '~/composables/useAppI18n'
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { FileText, Pencil, Plus, RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import PageHeader from '~/components/common/PageHeader.vue'
import PageSection from '~/components/common/PageSection.vue'
import PageState from '~/components/common/PageState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge, { type StatusTone } from '~/components/common/StatusBadge.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import type { ErrorTemplate, ErrorTemplateVersion } from '~/types/maintenance'

definePageMeta({ layout: 'shadcn-dashboard' })

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const route = useRoute()
const templateRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const templates = ref<ErrorTemplate[]>([])
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
/** By id, then by error code (tickets and PLC exports know the code). */
const template = computed(() => {
  const wanted = templateRef.value.toLowerCase()
  return templates.value.find(t => String(t.id).toLowerCase() === wanted)
    ?? templates.value.find(t => t.errorCode.toLowerCase() === wanted) ?? null
})
const { showSkeleton, track } = useInitialLoad(() => !!template.value)
const { canManageFunctionalSettings } = useRbacPermission()

usePageBreadcrumb(() => template.value?.errorCode ?? '', { title: () => (template.value ? `${template.value.errorCode} · ${t('tickets.templates.title')}` : t('tickets.templates.title')) })

async function loadTemplates() {
  try {
    const res = await apiV1<{ templates: ErrorTemplate[] }>('ticket-templates')
    templates.value = Array.isArray(res?.templates) ? res.templates : []
    loadError.value = null
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: '' }
      : { kind: 'error', message: fetchErrorMessage(caught, t('tickets.templates.detail.loadFailed')) }
  }
}

// ── Version history ─────────────────────────────────────────────────────────
const versions = ref<ErrorTemplateVersion[]>([])
const versionsLoaded = ref(false)
const versionsError = ref('')
async function loadVersions() {
  const id = template.value?.id
  if (!id) return
  try {
    const rows = await apiV1<ErrorTemplateVersion[]>(`ticket-templates/${encodeURIComponent(id)}/versions`)
    if (template.value?.id !== id) return
    versions.value = Array.isArray(rows) ? rows : []
    versionsError.value = ''
  } catch (caught) {
    if (template.value?.id !== id) return
    versions.value = []
    versionsError.value = asFetchError(caught)?.statusCode === 404 ? '' : fetchErrorMessage(caught, t('tickets.templates.detail.versionsFailed'))
  } finally {
    versionsLoaded.value = true
  }
}
watch(() => template.value?.id, (id, previous) => {
  if (!id || id === previous) return
  versions.value = []
  versionsLoaded.value = false
  void loadVersions()
})

const changeKinds = (kind: string) => kind.split(',').map(k => k.trim()).filter(Boolean)
const versionColumns = computed<DataTableColumn<ErrorTemplateVersion>[]>(() => [
  { key: 'version', label: t('tickets.templates.detail.colVersion'), class: 'whitespace-nowrap' },
  { key: 'changeKind', label: t('tickets.templates.detail.colChange') },
  { key: 'errorCode', label: t('tickets.templates.detail.colCode'), class: 'min-w-56' },
  { key: 'validFrom', label: t('tickets.templates.detail.colValidFrom'), class: 'whitespace-nowrap' },
  { key: 'createdBy', label: t('tickets.templates.detail.colBy'), hideBelow: 'md' }
])

const CATEGORY_TONE: Record<string, StatusTone> = { Error: 'bad', Prevention: 'info', Improvement: 'ok', ETC: 'neutral' }
const retired = computed(() => versions.value[0]?.isRetired === true)

const definition = computed<PropertyItem[]>(() => {
  const tpl = template.value
  if (!tpl) return []
  return [
    { key: 'code', label: t('tickets.templates.detail.errorCode'), value: tpl.errorCode, mono: true },
    { key: 'number', label: t('tickets.templates.detail.plcNumber'), value: tpl.numericCode != null ? String(tpl.numericCode) : t('common.words.none') },
    { key: 'group', label: t('tickets.templates.detail.errorGroup'), value: tpl.errorGroup },
    { key: 'state', label: t('tickets.templates.detail.startsAs'), value: tpl.targetKanbanState ? tEnum('tickets.status', tpl.targetKanbanState) : '' },
    { key: 'tags', label: t('tickets.templates.detail.defaultTags'), value: tpl.defaultTags?.join(', ') }
  ]
})
const scope = computed<PropertyItem[]>(() => {
  const tpl = template.value
  if (!tpl) return []
  const list = (values?: string[]) => (values?.length ? values.join(', ') : '')
  return [
    { key: 'machineTypes', label: t('tickets.templates.detail.machineTypes'), value: list(tpl.affectedMachineTypes) },
    { key: 'technologies', label: t('tickets.templates.detail.technologies'), value: list(tpl.assignedTechnologies) },
    { key: 'groups', label: t('tickets.templates.detail.machineGroups'), value: list(tpl.assignedMachineGroups) },
    { key: 'machines', label: t('tickets.templates.detail.stations'), value: tpl.assignedMachineIds?.length ? t('tickets.templates.detail.stationsNamed', { count: tpl.assignedMachineIds.length }) : '' }
  ]
})
const scoped = computed(() => scope.value.some(i => i.value))
const plc = computed<PropertyItem[]>(() => {
  const fb = template.value?.sampleFbState
  if (!fb) return []
  return [
    { key: 'block', label: t('tickets.templates.detail.functionBlock'), value: fb.blockName, mono: true },
    { key: 'state', label: t('tickets.templates.fbState'), value: [fb.state, fb.subState].filter(Boolean).join(' / '), mono: true },
    { key: 'error', label: t('tickets.templates.detail.blockErrorCode'), value: fb.errorCode, mono: true },
    { key: 'telemetry', label: t('tickets.templates.detail.telemetry'), value: template.value?.sampleTelemetryKeys?.join(', ') }
  ]
})
const facts = computed<PropertyItem[]>(() => {
  const tpl = template.value
  if (!tpl) return []
  const first = versions.value[versions.value.length - 1]
  const latest = versions.value[0]
  return [
    { key: 'version', label: t('tickets.templates.detail.currentVersion'), value: tpl.currentVersion ? `v${tpl.currentVersion}` : '' },
    { key: 'catalog', label: t('tickets.templates.detail.catalogRevision'), value: latest ? String(latest.catalogRevision) : '' },
    { key: 'created', label: t('tickets.templates.detail.created'), value: first ? formatDateTime(first.validFrom) : '', hint: first?.createdBy },
    { key: 'changed', label: t('tickets.templates.detail.lastChanged'), value: latest && latest !== first ? formatDateTime(latest.validFrom) : '', hint: latest !== first ? latest?.createdBy : null },
    { key: 'hash', label: t('tickets.templates.detail.contentHash'), value: tpl.contentHash ? tpl.contentHash.slice(0, 16) : '', mono: true },
    { key: 'id', label: t('tickets.templates.detail.recordId'), value: tpl.id, mono: true }
  ]
})

const refreshing = ref(false)
async function refresh() {
  refreshing.value = true
  try { await loadTemplates(); await loadVersions() } finally { refreshing.value = false }
}
onMounted(() => { void track(loadTemplates()) })
</script>

<template>
  <div class="pb-12" data-testid="ticket-template-page">
    <SkeletonPage v-if="showSkeleton" variant="detail" :label="t('tickets.templates.detail.loading')" />
    <PageState v-else-if="loadError && !template" :kind="loadError.kind" :entity="t('tickets.templates.detail.entity')" :message="loadError.message" back-to="/dashboard/tickets/templates" :back-label="t('tickets.templates.title')" @retry="refresh" />
    <PageState v-else-if="!template" kind="not-found" :entity="t('tickets.templates.detail.entity')" :reference="templateRef" back-to="/dashboard/tickets/templates" :back-label="t('tickets.templates.title')" />

    <div v-else class="space-y-6">
      <PageHeader :title="template.shortDescription || template.errorCode" :icon="FileText" back-to="/dashboard/tickets/templates" :back-label="t('tickets.templates.title')" test-id="ticket-template-title">
        <template #status>
          <StatusBadge :tone="CATEGORY_TONE[template.category] ?? 'neutral'" :label="tEnum('tickets.category', template.category)" data-testid="ticket-template-category" />
          <StatusBadge v-if="retired" tone="neutral" :label="t('tickets.templates.detail.retired')" />
        </template>
        <template #meta>
          <span class="font-mono text-[13px]">{{ template.errorCode }}</span>
          <span v-if="template.numericCode != null">{{ t('tickets.templates.detail.plcNumberMeta', { number: template.numericCode }) }}</span>
          <span v-if="template.currentVersion">{{ t('tickets.templates.detail.versionMeta', { version: template.currentVersion }) }}</span>
        </template>
        <template #actions>
          <Button as-child size="sm" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/tickets', query: { create: 'true', templateId: template.id || template.errorCode } }" data-testid="ticket-template-use"><Plus class="size-3.5" />{{ t('tickets.templates.detail.newTicket') }}</NuxtLink>
          </Button>
          <Button v-if="canManageFunctionalSettings" as-child size="sm" variant="outline" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/tickets/templates', query: { edit: template.id } }" data-testid="ticket-template-edit"><Pencil class="size-3.5" />{{ t('common.actions.edit') }}</NuxtLink>
          </Button>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" :aria-label="t('common.actions.refresh')" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
          </Button>
        </template>
      </PageHeader>

      <DetailLayout>
        <PageSection :title="t('tickets.templates.detail.definition')" data-testid="ticket-template-definition">
          <p v-if="template.detailedDescription" class="text-[13px] text-foreground whitespace-pre-wrap [overflow-wrap:anywhere] mb-4 max-w-prose">{{ template.detailedDescription }}</p>
          <PropertyList :items="definition" hide-empty />
        </PageSection>

        <PageSection :title="t('tickets.templates.detail.appliesTo')" :description="t('tickets.templates.detail.appliesToHint')">
          <PropertyList v-if="scoped" :items="scope" hide-empty />
          <p v-else class="text-[13px] text-muted-foreground">{{ t('tickets.templates.detail.everyStation') }}</p>
        </PageSection>

        <PageSection v-if="plc.some(i => i.value)" :title="t('tickets.templates.detail.plcState')" :description="t('tickets.templates.detail.plcStateHint')">
          <PropertyList :items="plc" hide-empty />
        </PageSection>

        <PageSection
          :title="t('tickets.templates.detail.versionHistory')"
          :count="versionsLoaded && !versionsError ? versions.length : null"
          :description="t('tickets.templates.detail.versionHistoryHint')"
          flush
          data-testid="ticket-template-versions"
        >
          <p v-if="!versionsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">{{ t('tickets.templates.detail.loadingVersions') }}</p>
          <p v-else-if="versionsError" class="px-4 py-6 text-sm text-muted-foreground">{{ versionsError }}</p>
          <EmptyState v-else-if="!versions.length" compact :title="t('tickets.templates.detail.noVersion')" :description="t('tickets.templates.detail.noVersionHint')" />
          <DataTable v-else :columns="versionColumns" :rows="versions" row-key="version" :caption="t('tickets.templates.detail.caption')">
            <template #cell-version="{ row }">
              <span class="font-medium tabular-nums">v{{ row.version }}</span>
              <span class="block text-xs text-muted-foreground tabular-nums">{{ t('tickets.templates.detail.catalogueRev', { revision: row.catalogRevision }) }}</span>
            </template>
            <template #cell-changeKind="{ row }">
              <span class="flex flex-wrap gap-1">
                <span v-for="kind in changeKinds(row.changeKind)" :key="kind" class="rounded-md border border-border bg-muted/40 px-1.5 py-0.5 text-xs">{{ tEnum('tickets.templates.changeKind', kind) }}</span>
                <StatusBadge v-if="row.isRetired" plain tone="neutral" :label="t('tickets.templates.detail.retiredLower')" />
              </span>
            </template>
            <template #cell-errorCode="{ row }">
              <span class="font-mono text-xs">{{ row.errorCode }}<template v-if="row.numericCode != null"> #{{ row.numericCode }}</template></span>
              <span class="block [overflow-wrap:anywhere]">{{ row.shortDescription }}</span>
              <span class="block text-xs text-muted-foreground">{{ tEnum('tickets.category', row.category) }} · {{ row.errorGroup }}</span>
            </template>
            <template #cell-validFrom="{ row }"><span class="tabular-nums text-muted-foreground">{{ formatDateTime(row.validFrom) }}</span></template>
            <template #cell-createdBy="{ row }">{{ row.createdBy || '—' }}</template>
          </DataTable>
        </PageSection>

        <template #rail>
          <PageSection :title="t('tickets.templates.detail.template')" plain :level="3">
            <PropertyList :items="facts" hide-empty dense data-testid="ticket-template-facts" />
          </PageSection>
          <PageSection :title="t('tickets.templates.detail.tickets')" plain :level="3">
            <NuxtLink :to="{ path: '/dashboard/tickets', query: { search: template.errorCode } }" class="text-[13px] text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">{{ t('tickets.templates.detail.ticketsWithCode') }}</NuxtLink>
          </PageSection>
        </template>
      </DetailLayout>
    </div>
  </div>
</template>
