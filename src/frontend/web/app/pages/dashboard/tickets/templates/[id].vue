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
import { enumLabel } from '~/utils/enumLabels'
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

usePageBreadcrumb(() => template.value?.errorCode ?? '', { title: () => (template.value ? `${template.value.errorCode} · Ticket Templates` : 'Ticket Templates') })

async function loadTemplates() {
  try {
    const res = await apiV1<{ templates: ErrorTemplate[] }>('ticket-templates')
    templates.value = Array.isArray(res?.templates) ? res.templates : []
    loadError.value = null
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: '' }
      : { kind: 'error', message: fetchErrorMessage(caught, 'The template catalogue could not be loaded.') }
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
    versionsError.value = asFetchError(caught)?.statusCode === 404 ? '' : fetchErrorMessage(caught, 'The version history could not be loaded.')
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
const versionColumns: DataTableColumn<ErrorTemplateVersion>[] = [
  { key: 'version', label: 'Version', class: 'whitespace-nowrap' },
  { key: 'changeKind', label: 'Change' },
  { key: 'errorCode', label: 'Code and name', class: 'min-w-56' },
  { key: 'validFrom', label: 'Valid from', class: 'whitespace-nowrap' },
  { key: 'createdBy', label: 'By', hideBelow: 'md' }
]

const CATEGORY_TONE: Record<string, StatusTone> = { Error: 'bad', Prevention: 'info', Improvement: 'ok', ETC: 'neutral' }
const retired = computed(() => versions.value[0]?.isRetired === true)

const definition = computed<PropertyItem[]>(() => {
  const t = template.value
  if (!t) return []
  return [
    { key: 'code', label: 'Error code', value: t.errorCode, mono: true },
    { key: 'number', label: 'PLC error number', value: t.numericCode != null ? String(t.numericCode) : 'None' },
    { key: 'group', label: 'Error group', value: t.errorGroup },
    { key: 'state', label: 'New tickets start as', value: enumLabel(t.targetKanbanState, '') },
    { key: 'tags', label: 'Default tags', value: t.defaultTags?.join(', ') }
  ]
})
const scope = computed<PropertyItem[]>(() => {
  const t = template.value
  if (!t) return []
  const list = (values?: string[]) => (values?.length ? values.join(', ') : '')
  return [
    { key: 'machineTypes', label: 'Machine types', value: list(t.affectedMachineTypes) },
    { key: 'technologies', label: 'Technologies', value: list(t.assignedTechnologies) },
    { key: 'groups', label: 'Machine groups', value: list(t.assignedMachineGroups) },
    { key: 'machines', label: 'Stations', value: t.assignedMachineIds?.length ? `${t.assignedMachineIds.length} named` : '' }
  ]
})
const scoped = computed(() => scope.value.some(i => i.value))
const plc = computed<PropertyItem[]>(() => {
  const fb = template.value?.sampleFbState
  if (!fb) return []
  return [
    { key: 'block', label: 'Function block', value: fb.blockName, mono: true },
    { key: 'state', label: 'State', value: [fb.state, fb.subState].filter(Boolean).join(' / '), mono: true },
    { key: 'error', label: 'Block error code', value: fb.errorCode, mono: true },
    { key: 'telemetry', label: 'Telemetry captured with the ticket', value: template.value?.sampleTelemetryKeys?.join(', ') }
  ]
})
const facts = computed<PropertyItem[]>(() => {
  const t = template.value
  if (!t) return []
  const first = versions.value[versions.value.length - 1]
  const latest = versions.value[0]
  return [
    { key: 'version', label: 'Current version', value: t.currentVersion ? `v${t.currentVersion}` : '' },
    { key: 'catalog', label: 'Catalogue revision', value: latest ? String(latest.catalogRevision) : '' },
    { key: 'created', label: 'Created', value: first ? formatDateTime(first.validFrom) : '', hint: first?.createdBy },
    { key: 'changed', label: 'Last changed', value: latest && latest !== first ? formatDateTime(latest.validFrom) : '', hint: latest !== first ? latest?.createdBy : null },
    { key: 'hash', label: 'Content hash', value: t.contentHash ? t.contentHash.slice(0, 16) : '', mono: true },
    { key: 'id', label: 'Record id', value: t.id, mono: true }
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
    <SkeletonPage v-if="showSkeleton" variant="detail" label="Loading the template…" />
    <PageState v-else-if="loadError && !template" :kind="loadError.kind" entity="ticket template" :message="loadError.message" back-to="/dashboard/tickets/templates" back-label="Ticket Templates" @retry="refresh" />
    <PageState v-else-if="!template" kind="not-found" entity="ticket template" :reference="templateRef" back-to="/dashboard/tickets/templates" back-label="Ticket Templates" />

    <div v-else class="space-y-6">
      <PageHeader :title="template.shortDescription || template.errorCode" :icon="FileText" back-to="/dashboard/tickets/templates" back-label="Ticket Templates" test-id="ticket-template-title">
        <template #status>
          <StatusBadge :tone="CATEGORY_TONE[template.category] ?? 'neutral'" :label="template.category" data-testid="ticket-template-category" />
          <StatusBadge v-if="retired" tone="neutral" label="Retired" />
        </template>
        <template #meta>
          <span class="font-mono text-[13px]">{{ template.errorCode }}</span>
          <span v-if="template.numericCode != null">PLC number {{ template.numericCode }}</span>
          <span v-if="template.currentVersion">version {{ template.currentVersion }}</span>
        </template>
        <template #actions>
          <Button as-child size="sm" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/tickets', query: { create: 'true', templateId: template.id || template.errorCode } }" data-testid="ticket-template-use"><Plus class="size-3.5" />New ticket from it</NuxtLink>
          </Button>
          <Button v-if="canManageFunctionalSettings" as-child size="sm" variant="outline" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/tickets/templates', query: { edit: template.id } }" data-testid="ticket-template-edit"><Pencil class="size-3.5" />Edit</NuxtLink>
          </Button>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
          </Button>
        </template>
      </PageHeader>

      <DetailLayout>
        <PageSection title="Definition" data-testid="ticket-template-definition">
          <p v-if="template.detailedDescription" class="text-[13px] text-foreground whitespace-pre-wrap [overflow-wrap:anywhere] mb-4 max-w-prose">{{ template.detailedDescription }}</p>
          <PropertyList :items="definition" hide-empty />
        </PageSection>

        <PageSection title="Applies to" description="Where the catalogue offers this definition when a ticket is created.">
          <PropertyList v-if="scoped" :items="scope" hide-empty />
          <p v-else class="text-[13px] text-muted-foreground">Every station: no machine type, technology or group is named.</p>
        </PageSection>

        <PageSection v-if="plc.some(i => i.value)" title="PLC state" description="The function-block state a machine-raised ticket of this definition reports.">
          <PropertyList :items="plc" hide-empty />
        </PageSection>

        <PageSection
          title="Version history"
          :count="versionsLoaded && !versionsError ? versions.length : null"
          description="Immutable snapshots, newest first. A ticket keeps the version it was created from."
          flush
          data-testid="ticket-template-versions"
        >
          <p v-if="!versionsLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading the versions…</p>
          <p v-else-if="versionsError" class="px-4 py-6 text-sm text-muted-foreground">{{ versionsError }}</p>
          <EmptyState v-else-if="!versions.length" compact title="No version is recorded." description="Built-in definitions and definitions from before versioning have no history." />
          <DataTable v-else :columns="versionColumns" :rows="versions" row-key="version" caption="Versions of this definition">
            <template #cell-version="{ row }">
              <span class="font-medium tabular-nums">v{{ row.version }}</span>
              <span class="block text-xs text-muted-foreground tabular-nums">catalogue rev. {{ row.catalogRevision }}</span>
            </template>
            <template #cell-changeKind="{ row }">
              <span class="flex flex-wrap gap-1">
                <span v-for="kind in changeKinds(row.changeKind)" :key="kind" class="rounded-md border border-border bg-muted/40 px-1.5 py-0.5 text-xs">{{ kind }}</span>
                <StatusBadge v-if="row.isRetired" plain tone="neutral" label="retired" />
              </span>
            </template>
            <template #cell-errorCode="{ row }">
              <span class="font-mono text-xs">{{ row.errorCode }}<template v-if="row.numericCode != null"> #{{ row.numericCode }}</template></span>
              <span class="block [overflow-wrap:anywhere]">{{ row.shortDescription }}</span>
              <span class="block text-xs text-muted-foreground">{{ row.category }} · {{ row.errorGroup }}</span>
            </template>
            <template #cell-validFrom="{ row }"><span class="tabular-nums text-muted-foreground">{{ formatDateTime(row.validFrom) }}</span></template>
            <template #cell-createdBy="{ row }">{{ row.createdBy || '—' }}</template>
          </DataTable>
        </PageSection>

        <template #rail>
          <PageSection title="Template" plain :level="3">
            <PropertyList :items="facts" hide-empty dense data-testid="ticket-template-facts" />
          </PageSection>
          <PageSection title="Tickets" plain :level="3">
            <NuxtLink :to="{ path: '/dashboard/tickets', query: { search: template.errorCode } }" class="text-[13px] text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">Tickets with this error code</NuxtLink>
          </PageSection>
        </template>
      </DetailLayout>
    </div>
  </div>
</template>
