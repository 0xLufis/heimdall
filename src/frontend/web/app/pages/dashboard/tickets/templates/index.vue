<script setup lang="ts">
import { countLabel } from '~/utils/plural'
import { apiV1 } from '~/utils/apiV1'
import { formatDateTime } from '~/utils/dateFormat'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { computed, ref, watch, onMounted } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import {
  FileText,
  Search,
  Plus,
  Cpu,
  ArrowRight,
  X,
  RefreshCw,
  Download,
  Edit2,
  ArrowLeft,
  CheckCircle2,
  History,
  FileWarning
} from 'lucide-vue-next'
import EmptyState from '~/components/common/EmptyState.vue'
import { enumLabel } from '~/utils/enumLabels'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { Badge } from '~/components/ui/badge'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '~/components/ui/card'
import {
  CATEGORIES, MACHINE_TYPES, TECHNOLOGIES,
  exportTwinCatDutXml
} from '~/utils/errorTemplateEngine'
import type { ErrorCatalogInfo, ErrorTemplate, ErrorTemplateVersion } from '~/types/maintenance'
import { listItemContext } from '~/utils/contextMenuActions'
import RbacButton from '~/components/common/RbacButton.vue'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { asFetchError, fetchErrorMessage, pageLoadFailure, type PageLoadFailure } from '~/utils/fetchError'
import PageState from '~/components/common/PageState.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { useConfirmDialog } from '~/composables/useConfirmDialog'

/** In-app confirmations (the browser's confirm() cannot be styled and is blocked by some kiosk browsers). */
const confirmDialog = useConfirmDialog()

definePageMeta({
  layout: 'shadcn-dashboard'
})

const router = useRouter()
const route = useRoute()
const { canManageFunctionalSettings } = useRbacPermission()

const activeCategory = ref<string>('All')
const selectedMachineType = ref<string>('All')
const selectedTechnology = ref<string>('All')
const searchQuery = ref('')
const isLoading = ref(false)
/** A filter or search is narrowing the list (an empty list then means "no match", not "no templates"). */
const filtersActive = computed(() => activeCategory.value !== 'All' || selectedMachineType.value !== 'All'
  || selectedTechnology.value !== 'All' || searchQuery.value.trim() !== '')
function clearFilters() {
  activeCategory.value = 'All'
  selectedMachineType.value = 'All'
  selectedTechnology.value = 'All'
  searchQuery.value = ''
}
const templates = ref<ErrorTemplate[]>([])
/** The last list load failed: shown in place of the list (`pageLoadFailure`); cleared by the next successful load. */
const loadFailure = ref<PageLoadFailure | null>(null)

// Create / Edit modal state
const showForm = ref(false)
const isEditing = ref(false)
const editingTemplateId = ref<string | null>(null)
const isSubmitting = ref(false)
const formError = ref<string | null>(null)
const formSuccess = ref(false)

const form = ref({
  errorCode: '',
  /** PLC error number (optional); kept as text for the input, sent as an integer. */
  numericCode: '',
  category: 'Error' as 'Prevention' | 'Error' | 'Improvement' | 'ETC',
  errorGroup: '',
  shortDescription: '',
  detailedDescription: '',
  targetKanbanState: 'Open', // Strictly Open
  defaultTags: '',
  machineTypes: [] as string[],
  technologies: [] as string[],
  machineGroups: [] as string[],
  fbBlockName: '',
  fbState: '',
  fbErrorCode: ''
})

async function fetchTemplates() {
  isLoading.value = true
  try {
    const params = new URLSearchParams()
    if (activeCategory.value !== 'All') params.set('category', activeCategory.value)
    if (selectedMachineType.value !== 'All') params.set('machineType', selectedMachineType.value)
    if (searchQuery.value.trim()) params.set('search', searchQuery.value.trim())

    const res = await apiV1<{ templates: ErrorTemplate[] }>(`ticket-templates?${params.toString()}`)
    if (res && res.templates) {
      let list = res.templates
      if (selectedTechnology.value !== 'All') {
        list = list.filter(t => t.assignedTechnologies?.includes(selectedTechnology.value))
      }
      templates.value = list
    }
    loadFailure.value = null
  } catch (caught) {
    // No invented list: the built-in catalogue is not what is stored, so a failed load shows the failure
    // (no access or an error with a retry) in place of the list, never the catalogue as if it were stored.
    templates.value = []
    loadFailure.value = pageLoadFailure(caught, {
      forbidden: 'Ticket templates are shown to signed-in users. Sign in again if your session has ended.',
      fallback: 'The ticket templates could not be loaded.'
    })
  } finally {
    isLoading.value = false
  }
}

function openCreateForm() {
  isEditing.value = false
  editingTemplateId.value = null
  formError.value = null
  formSuccess.value = false
  form.value = {
    errorCode: `E-CUST-${Math.floor(10 + Math.random() * 90)}`,
    numericCode: '',
    category: 'Error',
    errorGroup: 'Mechanical & Automation',
    shortDescription: '',
    detailedDescription: '',
    targetKanbanState: 'Open',
    defaultTags: '#Automation, #Maintenance',
    machineTypes: ['Pressing'],
    technologies: ['Assembly'],
    machineGroups: ['grp-line01'],
    fbBlockName: 'FB_StationControl',
    fbState: 'FAULT',
    fbErrorCode: '16#9901'
  }
  showForm.value = true
}

function openEditForm(tmpl: ErrorTemplate) {
  isEditing.value = true
  editingTemplateId.value = tmpl.id
  formError.value = null
  formSuccess.value = false
  form.value = {
    errorCode: tmpl.errorCode,
    numericCode: tmpl.numericCode != null ? String(tmpl.numericCode) : '',
    category: tmpl.category as any,
    errorGroup: tmpl.errorGroup,
    shortDescription: tmpl.shortDescription,
    detailedDescription: tmpl.detailedDescription,
    targetKanbanState: 'Open', // strict open
    defaultTags: tmpl.defaultTags.join(', '),
    machineTypes: tmpl.affectedMachineTypes ? [...tmpl.affectedMachineTypes] : [],
    technologies: tmpl.assignedTechnologies ? [...tmpl.assignedTechnologies] : [],
    machineGroups: tmpl.assignedMachineGroups ? [...tmpl.assignedMachineGroups] : [],
    fbBlockName: tmpl.sampleFbState?.blockName || '',
    fbState: tmpl.sampleFbState?.state || '',
    fbErrorCode: tmpl.sampleFbState?.errorCode || ''
  }
  showForm.value = true
}

async function handleSubmitForm() {
  if (!form.value.errorCode.trim() || !form.value.shortDescription.trim()) {
    formError.value = 'Error code and short description are required.'
    return
  }

  const numericText = form.value.numericCode.trim()
  const numericCode = numericText === '' ? null : Number(numericText)
  if (numericCode !== null && (!Number.isInteger(numericCode) || numericCode < 0)) {
    formError.value = 'The numeric code must be a whole number (0 or more).'
    return
  }

  isSubmitting.value = true
  formError.value = null

  const tagsArray = form.value.defaultTags
    .split(',')
    .map(t => t.trim())
    .filter(Boolean)
    .map(t => (t.startsWith('#') ? t : `#${t}`))

  const payload: any = {
    // The backend's GUID when editing; a new template gets one from the backend.
    ...(editingTemplateId.value ? { id: editingTemplateId.value } : {}),
    errorCode: form.value.errorCode.trim(),
    numericCode,
    category: form.value.category,
    errorGroup: form.value.errorGroup.trim() || 'General',
    shortDescription: form.value.shortDescription.trim(),
    detailedDescription: form.value.detailedDescription.trim(),
    targetKanbanState: 'Open', // strict
    defaultTags: tagsArray,
    affectedMachineTypes: form.value.machineTypes,
    assignedTechnologies: form.value.technologies,
    assignedMachineGroups: form.value.machineGroups,
    sampleFbState: form.value.fbBlockName ? {
      blockName: form.value.fbBlockName.trim(),
      state: form.value.fbState.trim() || 'FAULT',
      errorCode: form.value.fbErrorCode.trim() || undefined
    } : undefined
  }

  try {
    if (isEditing.value) {
      await $fetch('/api/tickets/templates', {
        method: 'PUT',
        body: payload
      })
    } else {
      await $fetch('/api/tickets/templates', {
        method: 'POST',
        body: payload
      })
    }
    formSuccess.value = true
    await Promise.all([fetchTemplates(), fetchCatalog()])
    setTimeout(() => {
      showForm.value = false
    }, 600)
  } catch (caught) {
    const err = asFetchError(caught)
    formError.value = err?.statusCode === 403
      ? 'Saving error templates needs the functional settings permission.'
      : fetchErrorMessage(err, 'Failed to save template.')
  } finally {
    isSubmitting.value = false
  }
}

const isImporting = ref(false)
const importMessage = ref<string | null>(null)

/** Loads the standard catalogue into the organisation (backend upsert by error code; existing codes are updated). */
async function importStandardCatalogue() {
  if (!(await confirmDialog.ask({ title: 'Import the standard error template catalogue?', description: 'The templates are imported into this organisation. Templates with the same error code are overwritten.', confirmLabel: 'Import catalogue', variant: 'default' }))) return
  isImporting.value = true
  importMessage.value = null
  try {
    const res = await $fetch<{ created: number; updated: number; unchanged?: number; rejected: string[]; catalogRevision?: number }>('/api/tickets/templates/import', { method: 'POST', body: { seed: true } })
    importMessage.value = `Imported: ${res.created} created, ${res.updated} updated (new version)` +
      `${res.unchanged ? `, ${res.unchanged} unchanged` : ''}${res.rejected?.length ? `, ${res.rejected.length} rejected` : ''}` +
      `${res.catalogRevision ? ` - catalog revision ${res.catalogRevision}` : ''}.`
    await Promise.all([fetchTemplates(), fetchCatalog()])
  } catch (caught) {
    const err = asFetchError(caught)
    importMessage.value = err?.data?.message || err?.statusMessage || 'Import failed.'
  } finally {
    isImporting.value = false
  }
}

async function handleDeleteTemplate() {
  if (!editingTemplateId.value) return
  if (!(await confirmDialog.ask({ title: `Delete template ${form.value.errorCode}?`, description: 'The ticket template is deleted; tickets already raised with it keep their text. This cannot be undone.', confirmLabel: 'Delete template' }))) return
  isSubmitting.value = true
  formError.value = null
  try {
    await apiV1(`ticket-templates/${encodeURIComponent(editingTemplateId.value)}`, { method: 'DELETE' })
    showForm.value = false
    await Promise.all([fetchTemplates(), fetchCatalog()])
  } catch (caught) {
    const err = asFetchError(caught)
    formError.value = err?.statusCode === 403
      ? 'This template cannot be deleted with your permissions (shared templates: platform administrators only).'
      : fetchErrorMessage(err, 'Failed to delete template.')
  } finally {
    isSubmitting.value = false
  }
}

function triggerDownloadDut() {
  try {
    const xml = exportTwinCatDutXml(templates.value, catalog.value?.revision)
    const blob = new Blob([xml], { type: 'application/xml;charset=utf-8' })
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = url
    link.download = 'E_HeimdallErrorCode.TcDUT'
    document.body.appendChild(link)
    link.click()
    document.body.removeChild(link)
    URL.revokeObjectURL(url)
  } catch (e) {
    console.error('Failed to export TwinCAT DUT', e)
  }
}

function instantiateTicket(tmpl: ErrorTemplate) {
  router.push({
    path: '/dashboard/tickets',
    query: {
      create: 'true',
      templateId: tmpl.id || tmpl.errorCode
    }
  })
}

/** Right-click menu of a template card: the card's own actions. */
function templateContext(tmpl: ErrorTemplate) {
  return listItemContext('Ticket template', { id: tmpl.id, name: tmpl.shortDescription || tmpl.errorCode, code: tmpl.errorCode }, [
    { id: 'create-ticket', label: 'Create Ticket From Template', icon: 'add', run: () => instantiateTicket(tmpl) },
    ...(canManageFunctionalSettings.value ? [{ id: 'edit', label: 'Edit Template', icon: 'edit' as const, run: () => openEditForm(tmpl) }] : [])
  ])
}

function getCategoryColor(cat: string) {
  switch (cat) {
    case 'Prevention': return 'text-emerald-700 dark:text-emerald-300 bg-emerald-500/10 border-emerald-500/20'
    case 'Improvement': return 'text-sky-700 dark:text-sky-300 bg-sky-500/10 border-sky-500/20'
    case 'ETC': return 'text-amber-700 dark:text-amber-300 bg-amber-500/10 border-amber-500/20'
    default: return 'text-rose-700 dark:text-rose-300 bg-rose-500/10 border-rose-500/20'
  }
}

watch([activeCategory, selectedMachineType, selectedTechnology], () => {
  fetchTemplates()
})

let debounceTimer: ReturnType<typeof setTimeout> | undefined
watch(searchQuery, () => {
  clearTimeout(debounceTimer)
  debounceTimer = setTimeout(() => {
    fetchTemplates()
  }, 200)
})

/** Catalog revision (what PLC programs report as `catalogVersion`) and its recent history. */
const catalog = ref<ErrorCatalogInfo | null>(null)
async function fetchCatalog() {
  try {
    catalog.value = await apiV1<ErrorCatalogInfo>('ticket-templates/catalog', { query: { limit: 20 } })
  } catch {
    catalog.value = null
  }
}

// Version history drawer of one definition.
const historyTemplate = ref<ErrorTemplate | null>(null)
const historyVersions = ref<ErrorTemplateVersion[]>([])
const historyLoading = ref(false)
const historyError = ref<string | null>(null)

async function openHistory(tmpl: ErrorTemplate) {
  historyTemplate.value = tmpl
  historyVersions.value = []
  historyError.value = null
  historyLoading.value = true
  try {
    historyVersions.value = await apiV1<ErrorTemplateVersion[]>(`ticket-templates/${encodeURIComponent(tmpl.id)}/versions`)
  } catch (caught) {
    const err = asFetchError(caught)
    historyError.value = err?.statusCode === 404 ? 'No recorded versions for this template.' : fetchErrorMessage(err, 'Failed to load the version history.')
  } finally {
    historyLoading.value = false
  }
}

function changeKindLabels(kind: string) {
  return kind.split(',').map(k => k.trim()).filter(Boolean)
}

// Skeleton grid until the first list load settles; a failed load shows the failure instead of the list.
// Filter and search reloads keep the grid on screen (dimmed while they run).
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()

onMounted(async () => {
  fetchCatalog()
  await trackInitialLoad(fetchTemplates())
  // "Edit" on a template's own page lands here with ?edit=<id>: open the form on that definition.
  const wanted = typeof route.query?.edit === 'string' ? route.query.edit : ''
  const target = wanted ? templates.value.find(t => t.id === wanted) : undefined
  if (target && canManageFunctionalSettings.value) openEditForm(target)
})
</script>

<template>
  <div class="space-y-6 pb-16">
    <!-- Header with Breadcrumb and Actions -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-4 border-b border-border">
      <div class="flex items-center gap-3">
        <Button as-child variant="ghost" size="icon" class="rounded-lg h-9 w-9 text-muted-foreground hover:text-foreground">
          <NuxtLink to="/dashboard/tickets" aria-label="Back to tickets">
            <ArrowLeft class="size-4" aria-hidden="true" />
          </NuxtLink>
        </Button>
        <div>
          <div class="flex items-center gap-2.5">
            <h1 class="text-2xl font-bold tracking-tight text-foreground">
              Ticket Templates
            </h1>
            <Badge variant="outline" class="border-indigo-500/30 text-indigo-600 dark:text-indigo-400 bg-indigo-500/10 text-xs">
              {{ templates.length }} Profiles
            </Badge>
            <Badge
              v-if="catalog"
              variant="outline"
              class="text-xs"
              data-testid="templates-catalog-revision"
              :title="catalog.revisions[0] ? `Last change: ${catalog.revisions[0].source}, ${countLabel(catalog.revisions[0].changedDefinitions, 'definition')}, ${formatDateTime(catalog.revisions[0].createdAt)}` : 'No changes recorded yet'"
            >
              Catalog rev. {{ catalog.revision }}
            </Badge>
          </div>
          <p class="text-sm text-muted-foreground mt-0.5">
            Standardized failure modes, automated PLC telemetry signatures, and Beckhoff TwinCAT .TcDUT export
          </p>
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <Button
          variant="outline"
          size="sm"
          @click="triggerDownloadDut"
          class="border-border bg-card hover:bg-muted text-foreground rounded-lg px-3 h-8 text-xs font-medium flex items-center gap-1.5 transition-colors"
          title="Export TwinCAT 3 .TcDUT IEC 61131-3 error enum file"
        >
          <Download class="size-3.5 text-indigo-600 dark:text-indigo-400" />
          <span>Export TwinCAT .TcDUT</span>
        </Button>

        <RbacButton
          size="sm"
          variant="outline"
          capability="canManageFunctionalSettings"
          :disabled="isImporting"
          data-testid="templates-import-standard"
          title="Import the standard error template catalogue into this organisation"
          class="rounded-lg px-3 h-8 text-xs font-medium flex items-center gap-1.5"
          @click="importStandardCatalogue"
        >
          <RefreshCw class="size-3.5" :class="{ 'animate-spin': isImporting }" />
          <span>Import standard catalogue</span>
        </RbacButton>

        <RbacButton
          size="sm"
          capability="canManageFunctionalSettings"
          @click="openCreateForm"
          class="bg-primary hover:bg-primary/90 text-primary-foreground rounded-lg px-3.5 h-8 text-xs font-medium flex items-center gap-1.5 transition-colors"
        >
          <Plus class="size-3.5" />
          <span>New Template</span>
        </RbacButton>
      </div>
    </div>

    <p v-if="importMessage" class="text-xs text-muted-foreground" data-testid="templates-import-message">{{ importMessage }}</p>

    <!-- Filter & Scope Bar -->
    <div class="flex flex-col md:flex-row md:items-center justify-between gap-4 bg-card border border-border p-4 rounded-lg">
      <!-- Category Tabs -->
      <div class="flex items-center gap-1.5 overflow-x-auto pb-1 md:pb-0">
        <Button
          variant="ghost"
          size="sm"
          @click="activeCategory = 'All'"
          :class="activeCategory === 'All' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground'"
          class="rounded-lg h-8 text-xs"
        >
          All
        </Button>
        <Button
          v-for="cat in CATEGORIES"
          :key="cat"
          variant="ghost"
          size="sm"
          @click="activeCategory = cat"
          :class="activeCategory === cat ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground'"
          class="rounded-lg h-8 text-xs"
        >
          {{ enumLabel(cat) }}
        </Button>
      </div>

      <!-- Search & Filters -->
      <div class="flex flex-wrap items-center gap-2.5">
        <div class="relative w-full sm:w-64">
          <Search class="absolute left-2.5 top-1/2 -translate-y-1/2 size-3.5 text-muted-foreground" />
          <Input
            v-model="searchQuery"
            placeholder="Search code, title, tags..."
            class="pl-8 h-8 text-xs bg-background rounded-lg border-border"
          />
        </div>

        <!-- Machine Type Filter -->
        <SearchableSelect
          v-model="selectedMachineType"
          aria-label="Machine type"
          class="w-52"
          :options="[{ id: 'All', label: 'All Machine Types' }, ...MACHINE_TYPES.map(m => ({ id: m, label: m }))]"
          size="sm"
        />

        <!-- Technology Filter -->
        <SearchableSelect
          v-model="selectedTechnology"
          aria-label="Technology"
          class="w-44"
          :options="[{ id: 'All', label: 'All Technologies' }, ...TECHNOLOGIES.map(t => ({ id: t, label: t }))]"
          size="sm"
        />
      </div>
    </div>

    <!-- Template Grid -->
    <SkeletonCardGrid v-if="showSkeleton" :count="6" grid-class="grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-4" card-class="h-72" data-testid="templates-skeleton" />
    <PageState
      v-else-if="loadFailure"
      :kind="loadFailure.kind"
      entity="template list"
      :message="loadFailure.message"
      data-testid="templates-load-failure"
      @retry="fetchTemplates"
    />
    <EmptyState
      v-else-if="templates.length === 0 && filtersActive"
      :icon="FileWarning"
      title="No templates match these filters"
      description="Change the category, technology or search, or clear the filters."
      data-testid="templates-empty-filtered"
    >
      <Button size="sm" variant="outline" class="h-8 text-xs" @click="clearFilters">Clear filters</Button>
    </EmptyState>
    <EmptyState
      v-else-if="templates.length === 0"
      :icon="FileWarning"
      title="No ticket templates yet"
      description="Templates describe known faults (error code, category, recommended actions) so tickets start filled in. Import the standard catalogue or create one."
      data-testid="templates-empty"
    >
      <RbacButton
        size="sm"
        variant="outline"
        capability="canManageFunctionalSettings"
        :disabled="isImporting"
        class="h-8 text-xs gap-1.5"
        @click="importStandardCatalogue"
      >
        <RefreshCw class="size-3.5" :class="{ 'animate-spin': isImporting }" />
        <span>Import standard catalogue</span>
      </RbacButton>
      <RbacButton size="sm" capability="canManageFunctionalSettings" class="h-8 text-xs gap-1.5" @click="openCreateForm">
        <Plus class="size-3.5" />
        <span>New template</span>
      </RbacButton>
    </EmptyState>
    <div v-else class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-4 transition-opacity" :class="{ 'opacity-70': isLoading }" :aria-busy="isLoading">
      <Card
        v-for="tmpl in templates"
        :key="tmpl.id"
        v-ctx="templateContext(tmpl)"
        class="bg-card border-border hover:border-border/80 transition-colors rounded-lg flex flex-col justify-between group"
      >
        <CardHeader class="pb-3">
          <div class="flex items-start justify-between gap-2">
            <div class="flex items-center gap-2">
              <NuxtLink
                :to="`/dashboard/tickets/templates/${encodeURIComponent(tmpl.id || tmpl.errorCode)}`"
                class="font-mono text-xs font-medium text-foreground bg-muted px-2 py-0.5 rounded-md border border-border hover:underline focus-visible:outline-2 focus-visible:outline-ring"
                :title="`Open ${tmpl.errorCode}: definition and version history`"
                data-testid="template-open"
              >{{ tmpl.errorCode }}</NuxtLink>
              <span v-if="tmpl.numericCode != null" class="font-mono text-2xs text-muted-foreground" title="Numeric PLC error code">#{{ tmpl.numericCode }}</span>
              <Badge variant="outline" :class="getCategoryColor(tmpl.category)" class="text-2xs font-semibold">
                {{ tmpl.category }}
              </Badge>
            </div>
            <div class="flex items-center gap-1 opacity-80 group-hover:opacity-100 transition-opacity">
              <Button
                v-if="tmpl.currentVersion"
                variant="ghost"
                size="sm"
                @click="openHistory(tmpl)"
                class="h-7 px-1.5 rounded-md text-2xs font-mono text-muted-foreground hover:text-foreground flex items-center gap-1"
                :title="`Version ${tmpl.currentVersion}: show version history`"
                data-testid="template-version-history"
              >
                <History class="size-3" />
                <span>v{{ tmpl.currentVersion }}</span>
              </Button>
              <Button
                v-if="canManageFunctionalSettings"
                variant="ghost"
                size="icon"
                @click="openEditForm(tmpl)"
                :aria-label="`Edit ${tmpl.errorCode}`"
                class="size-7 rounded-md text-muted-foreground hover:text-foreground"
                title="Edit Template"
              >
                <Edit2 class="size-3.5" />
              </Button>
            </div>
          </div>

          <CardTitle class="text-sm font-semibold text-foreground pt-1.5 leading-snug">
            {{ tmpl.shortDescription }}
          </CardTitle>
          <CardDescription class="text-xs text-muted-foreground line-clamp-2">
            {{ tmpl.detailedDescription }}
          </CardDescription>
        </CardHeader>

        <CardContent class="pt-0 space-y-3">
          <!-- PLC Function Block & Error Code -->
          <div v-if="tmpl.sampleFbState" class="p-2 rounded-lg bg-muted/60 border border-border/80 space-y-1 font-mono text-xs">
            <div class="flex items-center justify-between text-muted-foreground">
              <span>PLC Block:</span>
              <span class="font-semibold text-foreground">{{ tmpl.sampleFbState.blockName }}</span>
            </div>
            <div v-if="tmpl.sampleFbState.errorCode" class="flex items-center justify-between text-muted-foreground">
              <span>Error Word:</span>
              <span class="text-indigo-600 dark:text-indigo-400 font-bold">{{ tmpl.sampleFbState.errorCode }}</span>
            </div>
          </div>

          <!-- Technologies & Machine Types -->
          <div class="flex flex-wrap gap-1 text-xs">
            <span
              v-for="tech in (tmpl.assignedTechnologies || [])"
              :key="tech"
              class="px-1.5 py-0.5 rounded bg-cyan-500/10 text-cyan-700 dark:text-cyan-300 border border-cyan-500/20 font-medium"
            >
              {{ tech }}
            </span>
            <span
              v-for="mach in (tmpl.affectedMachineTypes || []).slice(0, 2)"
              :key="mach"
              class="px-1.5 py-0.5 rounded bg-muted text-muted-foreground font-mono"
            >
              {{ mach }}
            </span>
          </div>

          <!-- Bottom Footer Action -->
          <div class="pt-2 border-t border-border flex items-center justify-between">
            <span class="text-2xs text-muted-foreground">Initial: <strong class="text-foreground">Open</strong></span>
            <Button
              size="sm"
              variant="outline"
              @click="instantiateTicket(tmpl)"
              class="h-7 px-2.5 text-xs text-indigo-600 dark:text-indigo-400 border-indigo-500/30 hover:bg-indigo-500/10 rounded-lg flex items-center gap-1"
            >
              <span>Use Template</span>
              <ArrowRight class="size-3" />
            </Button>
          </div>
        </CardContent>
      </Card>
    </div>

    <!-- Create / Edit Template Workbench Drawer (Zero Modal Overlays) -->
    <div
      v-if="showForm"
      class="fixed inset-y-0 right-0 z-50 w-full max-w-xl bg-card border-l border-border shadow-2xl overflow-y-auto animate-in slide-in-from-right duration-200 flex flex-col justify-between"
    >
      <div>
        <div class="flex items-center justify-between p-4 border-b border-border bg-muted/40">
          <div class="flex items-center gap-2">
            <FileText class="size-4 text-primary" />
            <h3 class="text-sm font-bold text-foreground">
              {{ isEditing ? 'Edit Ticket Template' : 'Create 4-Tier Ticket Template' }}
            </h3>
          </div>
          <Button variant="ghost" size="icon" class="size-7 rounded-lg text-muted-foreground" aria-label="Close the form" @click="showForm = false">
            <X class="size-4" />
          </Button>
        </div>

        <form @submit.prevent="handleSubmitForm" class="p-5 space-y-4 max-h-[80vh] overflow-y-auto">
          <div v-if="formError" class="p-3 rounded-lg bg-rose-500/10 border border-rose-500/20 text-rose-600 dark:text-rose-400 text-xs">
            {{ formError }}
          </div>
          <div v-if="formSuccess" class="p-3 rounded-lg bg-emerald-500/10 border border-emerald-500/20 text-emerald-600 dark:text-emerald-400 text-xs flex items-center gap-2">
            <CheckCircle2 class="size-4" />
            <span>Template saved successfully!</span>
          </div>

          <div class="grid grid-cols-2 gap-4">
            <div>
              <label class="text-2xs font-bold text-muted-foreground">Error Code (enum name) *</label>
              <Input v-model="form.errorCode" class="mt-1 h-8 text-xs font-mono" placeholder="E-MOT-01" required />
            </div>
            <div>
              <label class="text-2xs font-bold text-muted-foreground">Numeric Code</label>
              <Input v-model="form.numericCode" inputmode="numeric" class="mt-1 h-8 text-xs font-mono" placeholder="4012" data-testid="template-numeric-code" />
            </div>
          </div>
          <p class="text-2xs text-muted-foreground -mt-2">
            Changing the name, the number or any other field records a new version; PLCs built against an older catalog revision keep resolving to the version they knew.
          </p>

          <!-- Full width: in half a column the four categories wrapped onto a second row. -->
          <div>
            <label class="text-2xs font-bold text-muted-foreground">Category *</label>
            <SegmentedControl
              v-model="form.category"
              aria-label="Category"
              :options="CATEGORIES.map(cat => ({ value: cat, label: cat }))"
              block
              class="mt-1"
            />
          </div>

          <div>
            <label class="text-2xs font-bold text-muted-foreground">Short Description *</label>
            <Input v-model="form.shortDescription" class="mt-1 h-8 text-xs" placeholder="Axis Position Divergence" required />
          </div>

          <div>
            <label class="text-2xs font-bold text-muted-foreground">Detailed Description</label>
            <textarea
              v-model="form.detailedDescription"
              rows="3"
              class="mt-1 w-full rounded-md border border-border bg-background p-2 text-xs text-foreground focus:outline-none focus:ring-1 focus:ring-primary"
              placeholder="Root causes, recovery instructions, tool checks..."
            ></textarea>
          </div>

          <div class="grid grid-cols-2 gap-4">
            <div>
              <label class="text-2xs font-bold text-muted-foreground">Error Group</label>
              <Input v-model="form.errorGroup" class="mt-1 h-8 text-xs" placeholder="Motion & Drive" />
            </div>
            <div>
              <label class="text-2xs font-bold text-muted-foreground">Initial State (Enforced)</label>
              <Input model-value="Open" disabled aria-label="Initial state" class="mt-1 h-8 text-xs bg-muted" />
            </div>
          </div>

          <!-- PLC Function Block Linking -->
          <div class="p-3 bg-muted/40 rounded-lg border border-border space-y-3">
            <h4 class="text-xs font-bold text-foreground flex items-center gap-1.5">
              <Cpu class="size-3.5 text-indigo-600 dark:text-indigo-400" />
              <span>TwinCAT PLC Function Block Binding</span>
            </h4>
            <div class="grid grid-cols-3 gap-2">
              <div>
                <label class="text-2xs text-muted-foreground">FB Name</label>
                <Input v-model="form.fbBlockName" class="mt-0.5 h-7 text-xs font-mono" placeholder="FB_AxisControl" />
              </div>
              <div>
                <label class="text-2xs text-muted-foreground">State</label>
                <Input v-model="form.fbState" class="mt-0.5 h-7 text-xs font-mono" placeholder="ERROR_STOP" />
              </div>
              <div>
                <label class="text-2xs text-muted-foreground">Hex Code</label>
                <Input v-model="form.fbErrorCode" class="mt-0.5 h-7 text-xs font-mono" placeholder="16#4330" />
              </div>
            </div>
          </div>

          <!-- Technologies Checklist -->
          <div>
            <label class="text-2xs font-bold text-muted-foreground">Assigned Technologies</label>
            <div class="mt-1.5 flex flex-wrap gap-1.5">
              <label
                v-for="tech in TECHNOLOGIES"
                :key="tech"
                class="flex items-center gap-1.5 px-2 py-1 rounded-md border border-border text-xs cursor-pointer select-none"
                :class="form.technologies.includes(tech) ? 'bg-primary/10 border-primary/40 text-primary font-medium' : 'bg-background text-muted-foreground'"
              >
                <input
                  type="checkbox"
                  :value="tech"
                  v-model="form.technologies"
                  class="size-3 rounded text-primary focus:ring-0"
                />
                <span>{{ tech }}</span>
              </label>
            </div>
          </div>

          <!-- Tags -->
          <div>
            <label class="text-2xs font-bold text-muted-foreground">Default Tags (Comma separated)</label>
            <Input v-model="form.defaultTags" class="mt-1 h-8 text-xs font-mono" placeholder="#Motion, #Axis, #Servo" />
          </div>

          <div class="pt-3 border-t border-border flex items-center justify-end gap-2">
            <Button v-if="isEditing" type="button" variant="ghost" size="sm" :disabled="isSubmitting" class="mr-auto rounded-lg h-8 text-xs text-destructive" @click="handleDeleteTemplate">
              Delete
            </Button>
            <Button type="button" variant="outline" size="sm" @click="showForm = false" class="rounded-lg h-8 text-xs">
              Cancel
            </Button>
            <Button type="submit" size="sm" :disabled="isSubmitting" class="rounded-lg h-8 text-xs bg-primary text-primary-foreground font-medium">
              {{ isSubmitting ? 'Saving...' : isEditing ? 'Save Changes' : 'Create Template' }}
            </Button>
          </div>
        </form>
      </div>
    </div>

    <!-- Version history of one definition -->
    <div
      v-if="historyTemplate"
      class="fixed inset-y-0 right-0 z-50 w-full max-w-lg bg-card border-l border-border shadow-2xl overflow-y-auto animate-in slide-in-from-right duration-200"
      data-testid="template-history-drawer"
    >
      <div class="flex items-center justify-between p-4 border-b border-border bg-muted/40">
        <div class="flex items-center gap-2">
          <History class="size-4 text-primary" />
          <h3 class="text-sm font-bold text-foreground">Version history: <span class="font-mono">{{ historyTemplate.errorCode }}</span></h3>
        </div>
        <Button variant="ghost" size="icon" class="size-7 rounded-lg text-muted-foreground" aria-label="Close the history" @click="historyTemplate = null">
          <X class="size-4" />
        </Button>
      </div>
      <div class="p-4 space-y-3 text-xs">
        <p v-if="historyLoading" class="text-muted-foreground">Loading...</p>
        <p v-else-if="historyError" class="text-rose-600 dark:text-rose-400">{{ historyError }}</p>
        <ol v-else class="space-y-2">
          <li v-for="v in historyVersions" :key="v.version" class="rounded-lg border border-border p-2.5 space-y-1">
            <div class="flex flex-wrap items-center gap-2">
              <Badge variant="outline" class="text-xs font-mono">v{{ v.version }}</Badge>
              <span class="font-mono font-semibold text-foreground">{{ v.errorCode }}</span>
              <span v-if="v.numericCode != null" class="font-mono text-muted-foreground">#{{ v.numericCode }}</span>
              <Badge v-for="k in changeKindLabels(v.changeKind)" :key="k" variant="outline" class="text-xs">{{ k }}</Badge>
            </div>
            <p class="text-foreground">{{ v.shortDescription }}</p>
            <p class="text-2xs text-muted-foreground">
              Catalog rev. {{ v.catalogRevision }} - {{ formatDateTime(v.validFrom) }}<span v-if="v.createdBy"> - {{ v.createdBy }}</span>
              <span class="font-mono" :title="v.contentHash"> - {{ v.contentHash.slice(0, 10) }}</span>
            </p>
          </li>
        </ol>
      </div>
    </div>
    <ConfirmActionDialog v-bind="confirmDialog.props.value" @confirm="confirmDialog.confirm" @update:open="confirmDialog.setOpen" />
  </div>
</template>
