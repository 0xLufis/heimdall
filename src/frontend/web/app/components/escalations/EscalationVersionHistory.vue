<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { computed, ref, watch } from 'vue'
import { History, RotateCcw } from 'lucide-vue-next'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '~/components/ui/sheet'
import { asFetchError, backendErrorMessage } from '~/utils/fetchError'
import { diffMatrices, type EscalationMatrix, type MatrixVersionDetail, type MatrixVersionSummary } from '~/utils/escalationMatrix'

/**
 * Saved versions of the matrix (newest first): who saved what when and why. Selecting one shows what differs from
 * the matrix in force; managers restore it (saved as a new version, nothing is overwritten).
 */
const props = defineProps<{
  open: boolean
  current: EscalationMatrix | null
  currentVersion: number
  canEdit: boolean
  organizationQuery?: Record<string, string>
}>()

const emit = defineEmits<{ 'update:open': [open: boolean]; restore: [version: number] }>()

const versions = ref<MatrixVersionSummary[]>([])
const loading = ref(false)
const error = ref('')
const selected = ref<MatrixVersionDetail | null>(null)
const selectedVersion = ref<number | null>(null)

async function load() {
  loading.value = true
  error.value = ''
  try {
    versions.value = await apiV1<MatrixVersionSummary[]>('/api/v1/escalations/matrix/versions', { query: props.organizationQuery })
  } catch (caught) {
    error.value = backendErrorMessage(asFetchError(caught)?.data, 'The version history could not be loaded.')
  } finally {
    loading.value = false
  }
}

async function select(version: number) {
  selectedVersion.value = version
  selected.value = null
  try {
    selected.value = await apiV1<MatrixVersionDetail>(`/api/v1/escalations/matrix/versions/${version}`, { query: props.organizationQuery })
  } catch (caught) {
    error.value = backendErrorMessage(asFetchError(caught)?.data, `Version ${version} could not be loaded.`)
  }
}

watch(() => props.open, (open) => {
  if (open) {
    selected.value = null
    selectedVersion.value = null
    void load()
  }
})

const changes = computed(() => selected.value && props.current ? diffMatrices(props.current, selected.value.definition) : [])
const when = (iso: string) => new Date(iso).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' })
</script>

<template>
  <Sheet :open="open" @update:open="emit('update:open', $event)">
    <SheetContent side="right" class="w-full sm:max-w-lg overflow-y-auto" data-testid="escalation-version-history">
      <SheetHeader>
        <SheetTitle class="flex items-center gap-2"><History class="size-4" /> Matrix history</SheetTitle>
        <SheetDescription>Every save is kept. Restoring saves the old matrix as a new version.</SheetDescription>
      </SheetHeader>

      <div class="px-4 pb-6 space-y-4">
        <p v-if="error" class="text-sm text-destructive" role="alert">{{ error }}</p>
        <p v-if="loading" class="text-sm text-muted-foreground">Loading…</p>
        <p v-else-if="versions.length === 0 && !error" class="text-sm text-muted-foreground">
          Nothing saved yet: the matrix in force is the inherited or built-in default.
          <button type="button" class="text-primary hover:underline cursor-pointer" @click="select(0)">Compare with the built-in default</button>
        </p>

        <ol class="space-y-1.5">
          <li v-for="v in versions" :key="v.version">
            <button
              type="button"
              class="w-full rounded-lg border p-2.5 text-left hover:bg-muted/50 cursor-pointer"
              :class="selectedVersion === v.version ? 'border-foreground' : 'border-border'"
              :data-version="v.version"
              @click="select(v.version)"
            >
              <span class="flex items-center justify-between gap-2 text-sm">
                <span class="font-semibold">Version {{ v.version }}<span v-if="v.current" class="ml-1.5 rounded bg-muted px-1.5 py-0.5 text-xs font-semibold">in force</span></span>
                <span class="text-xs text-muted-foreground tabular-nums">{{ when(v.createdAt) }}</span>
              </span>
              <span class="block text-xs text-muted-foreground">{{ v.createdBy || 'unknown' }}<template v-if="v.restoredFromVersion !== null && v.restoredFromVersion !== undefined"> · restored v{{ v.restoredFromVersion }}</template></span>
              <span v-if="v.changeNote" class="mt-1 block text-xs text-foreground/90">“{{ v.changeNote }}”</span>
            </button>
          </li>
        </ol>

        <div v-if="selected" class="rounded-lg border border-border p-3 space-y-2" data-testid="version-diff">
          <p class="text-sm font-semibold">
            {{ selected.version === 0 ? 'Built-in default' : `Version ${selected.version}` }} against version {{ currentVersion }} (in force)
          </p>
          <p class="text-2xs text-muted-foreground">What restoring it would change (in force ⇒ restored):</p>
          <p v-if="changes.length === 0" class="text-xs text-muted-foreground">Identical to the matrix in force.</p>
          <ul v-else class="space-y-1 text-xs">
            <li v-for="(c, i) in changes" :key="i" class="flex gap-2">
              <span class="shrink-0 rounded bg-muted px-1 text-2xs text-muted-foreground">{{ c.kind }}</span>
              <span>{{ c.text }}</span>
            </li>
          </ul>
          <button
            v-if="canEdit && changes.length > 0"
            type="button"
            class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md bg-primary text-primary-foreground text-xs font-medium cursor-pointer"
            data-testid="restore-version"
            @click="emit('restore', selected.version)"
          >
            <RotateCcw class="size-3.5" /> Restore {{ selected.version === 0 ? 'the default' : `version ${selected.version}` }}
          </button>
        </div>
      </div>
    </SheetContent>
  </Sheet>
</template>
