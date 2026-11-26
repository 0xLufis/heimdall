<script setup lang="ts">
/**
 * Diagnostic snapshots of a controller: capture, payload view, history and JSON export. A debug feature, compiled
 * only into dev builds (`__HEIMDALL_DEV__`; the telemetry stream page loads it lazily and a production build drops
 * it) and shown there with HEIMDALL_ENABLE_DEBUG.
 */
import { apiV1 } from '~/utils/apiV1'
import { formatDateTime } from '~/utils/dateFormat'
import { computed, ref } from 'vue'
import { Zap, AlertTriangle, CheckCircle2, Download, Eye, History, Loader2, Copy, Check, FileText, X } from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { Badge } from '@/components/ui/badge'
import { Dialog, DialogContent, DialogHeader, DialogTitle, DialogDescription } from '~/components/ui/dialog'
import RbacButton from '@/components/common/RbacButton.vue'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { ORGANIZATIONLESS_CONTROL_HINT, mayControlClientPc, organizationlessRefusalMessage } from '~/utils/organizationlessControl'
import { useRbacPermission } from '~/composables/useRbacPermission'

const props = defineProps<{
  controller: { id: string; hostname?: string | null; name?: string | null; organizationId?: string | null } | null
}>()

const { checkCapability } = useRbacPermission()
// A client PC without an organisation: system administrators only (the backend answers 403 and queues nothing).
const organizationlessBlocked = computed(() => !mayControlClientPc(props.controller?.organizationId, checkCapability('canAdministerSystem')))

interface DiagnosticSnapshotSummary {
  id: string
  clientPcId: string
  hostname: string
  machineIdentifier?: string
  capturedByUserId: string
  capturedByUserName?: string
  capturedAtUtc: string
  payloadHashSha256: string
  payloadSizeBytes: number
  snapshotPayloadJson?: string
}

const isCapturingSnapshot = ref(false)
const latestSnapshot = ref<DiagnosticSnapshotSummary | null>(null)
const snapshotError = ref<string | null>(null)
const isPayloadModalOpen = ref(false)
const isHistoryModalOpen = ref(false)
const snapshotHistory = ref<DiagnosticSnapshotSummary[]>([])
const isLoadingHistory = ref(false)
const copiedHash = ref(false)

async function triggerDiagnosticSnapshot() {
  if (!props.controller || organizationlessBlocked.value) return
  isCapturingSnapshot.value = true
  snapshotError.value = null

  try {
    const res = await apiV1<DiagnosticSnapshotSummary>(
      `/api/v1/ClientPc/${encodeURIComponent(props.controller.id)}/snapshot`,
      { method: 'POST' }
    )
    latestSnapshot.value = res
  } catch (caught) {
    const err = asFetchError(caught)
    snapshotError.value = organizationlessRefusalMessage(caught, props.controller?.organizationId)
      ?? (fetchErrorMessage(err, 'Failed to capture diagnostic snapshot'))
  } finally {
    isCapturingSnapshot.value = false
  }
}

async function fetchSnapshotHistory() {
  if (!props.controller) return
  isLoadingHistory.value = true
  try {
    snapshotHistory.value = await apiV1<DiagnosticSnapshotSummary[]>(
      `/api/v1/ClientPc/${encodeURIComponent(props.controller.id)}/snapshots`
    )
  } catch (err) {
    console.error('Failed to load snapshot history', err)
  } finally {
    isLoadingHistory.value = false
  }
}

function openHistoryModal() {
  isHistoryModalOpen.value = true
  fetchSnapshotHistory()
}

function downloadSnapshot(snapshot: DiagnosticSnapshotSummary | null) {
  if (!snapshot) return
  const payloadStr = snapshot.snapshotPayloadJson || JSON.stringify(snapshot, null, 2)
  const blob = new Blob([payloadStr], { type: 'application/json' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `diagnostic_snapshot_${snapshot.hostname}_${new Date(snapshot.capturedAtUtc).toISOString().replace(/[:.]/g, '-')}.json`
  document.body.appendChild(a)
  a.click()
  document.body.removeChild(a)
  URL.revokeObjectURL(url)
}

async function copyHash(hash: string) {
  try {
    await navigator.clipboard.writeText(hash)
    copiedHash.value = true
    setTimeout(() => { copiedHash.value = false }, 2000)
  } catch (e) {
    console.error('Failed to copy hash', e)
  }
}
</script>

<template>
  <div class="space-y-3">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <span class="text-2xs font-semibold uppercase tracking-wide text-muted-foreground">Diagnostic snapshots (debug)</span>
      <div class="flex items-center gap-2">
        <Button
          variant="outline"
          size="sm"
          @click="openHistoryModal"
          class="border-border bg-card text-muted-foreground hover:text-foreground hover:bg-muted text-xs h-8"
          title="View Historical Snapshots"
        >
          <History class="size-3.5 mr-1 text-muted-foreground" />
          <span>History</span>
        </Button>
        <RbacButton
          capability="canManageEndpoints"
          variant="outline"
          size="sm"
          @click="triggerDiagnosticSnapshot"
          :disabled="isCapturingSnapshot || organizationlessBlocked"
          :title="organizationlessBlocked ? ORGANIZATIONLESS_CONTROL_HINT : undefined"
          class="border-border bg-card text-foreground hover:bg-muted text-xs h-8"
        >
          <Zap v-if="!isCapturingSnapshot" class="size-3.5 mr-1 text-amber-600 dark:text-amber-400" />
          <Loader2 v-else class="size-3.5 mr-1 text-amber-600 dark:text-amber-400 animate-spin" />
          <span>{{ isCapturingSnapshot ? 'Capturing...' : 'Snapshot' }}</span>
        </RbacButton>
      </div>
    </div>

    <p v-if="organizationlessBlocked" class="text-xs text-muted-foreground" data-testid="snapshot-organizationless-note">{{ ORGANIZATIONLESS_CONTROL_HINT }}</p>

    <!-- Error Alert Banner -->
    <div v-if="snapshotError" class="p-3 rounded-lg bg-rose-500/10 border border-rose-500/30 text-rose-600 dark:text-rose-400 text-xs font-medium flex items-center justify-between">
      <div class="flex items-center gap-2">
        <AlertTriangle class="size-4 shrink-0" />
        <span>{{ snapshotError }}</span>
      </div>
      <Button variant="ghost" size="sm" class="h-6 text-2xs text-rose-600 dark:text-rose-300 hover:bg-rose-500/20" @click="snapshotError = null">Dismiss</Button>
    </div>

    <!-- Real Diagnostic Snapshot Card -->
    <div v-if="latestSnapshot" class="p-3.5 rounded-lg bg-muted/30 border border-emerald-500/30 text-foreground space-y-2.5">
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
        <div class="flex items-center gap-2">
          <div class="p-1 rounded-md bg-emerald-500/20 text-emerald-600 dark:text-emerald-400">
            <CheckCircle2 class="size-4" />
          </div>
          <div>
            <span class="text-xs font-bold text-emerald-600 dark:text-emerald-400">Diagnostic Snapshot Captured</span>
            <span class="text-2xs text-muted-foreground ml-2">
              {{ formatDateTime(latestSnapshot.capturedAtUtc) }}
            </span>
          </div>
        </div>
        <div class="flex items-center gap-2">
          <Button
            size="sm"
            variant="outline"
            class="h-7 text-xs border-border bg-card text-foreground hover:bg-muted px-2.5"
            @click="isPayloadModalOpen = true"
          >
            <Eye class="size-3.5 mr-1 text-indigo-600 dark:text-indigo-400" />
            View Payload
          </Button>
          <Button
            size="sm"
            variant="outline"
            class="h-7 text-xs border-border bg-card text-foreground hover:bg-muted px-2.5"
            @click="downloadSnapshot(latestSnapshot)"
          >
            <Download class="size-3.5 mr-1 text-emerald-600 dark:text-emerald-400" />
            Download JSON
          </Button>
          <Button
            size="sm"
            variant="ghost"
            class="size-7 p-0 text-muted-foreground hover:text-foreground"
            @click="latestSnapshot = null"
          >
            <X class="size-3.5" />
          </Button>
        </div>
      </div>
      <div class="flex flex-wrap items-center gap-3 text-2xs text-muted-foreground pt-1 border-t border-border/80">
        <span>ID: <code class="text-foreground font-mono">{{ latestSnapshot.id.substring(0, 8) }}...</code></span>
        <span class="flex items-center gap-1">
          SHA-256:
          <code class="text-indigo-600 dark:text-indigo-300 font-mono">{{ latestSnapshot.payloadHashSha256.substring(0, 16) }}...</code>
          <button
            type="button"
            @click="copyHash(latestSnapshot.payloadHashSha256)"
            class="hover:text-foreground transition-colors"
            title="Copy full SHA-256 digest"
          >
            <Copy v-if="!copiedHash" class="size-3" />
            <Check v-else class="size-3 text-emerald-600 dark:text-emerald-400" />
          </button>
        </span>
        <span>Operator: <span class="text-foreground font-medium">{{ latestSnapshot.capturedByUserName || latestSnapshot.capturedByUserId }}</span></span>
        <span>Audit: <span class="text-emerald-600 dark:text-emerald-400 font-semibold">TISAX / NIS2 Recorded</span></span>
      </div>
    </div>

    <!-- Diagnostic Snapshot Payload Dialog -->
    <Dialog :open="isPayloadModalOpen" @update:open="isPayloadModalOpen = $event">
      <DialogContent :show-close="false" class="max-w-2xl bg-card border-border text-foreground p-0 overflow-hidden rounded-lg shadow-2xl">
        <DialogHeader class="p-5 border-b border-border bg-muted/30 flex flex-row items-center justify-between">
          <div class="flex items-center gap-2.5">
            <FileText class="size-5 text-indigo-600 dark:text-indigo-400" />
            <div>
              <DialogTitle class="text-base font-bold text-foreground">Diagnostic Snapshot Payload</DialogTitle>
              <DialogDescription class="text-xs text-muted-foreground">
                Node: {{ latestSnapshot?.hostname }} (Captured: {{ latestSnapshot ? formatDateTime(latestSnapshot.capturedAtUtc) : '' }})
              </DialogDescription>
            </div>
          </div>
          <div class="flex items-center gap-2">
            <Button
              size="sm"
              variant="outline"
              class="border-border bg-card text-foreground hover:bg-muted h-8 text-xs cursor-pointer"
              @click="downloadSnapshot(latestSnapshot)"
            >
              <Download class="size-3.5 mr-1 text-emerald-600 dark:text-emerald-400" />
              Download
            </Button>
            <Button
              size="icon"
              variant="ghost"
              class="h-8 w-8 text-muted-foreground hover:text-foreground rounded-lg cursor-pointer"
              @click="isPayloadModalOpen = false"
            >
              <X class="size-4" />
            </Button>
          </div>
        </DialogHeader>
        <div class="p-5 max-h-[500px] overflow-y-auto">
          <pre class="text-xs font-mono bg-background p-4 rounded-lg border border-border text-foreground overflow-x-auto whitespace-pre-wrap">{{ latestSnapshot?.snapshotPayloadJson || JSON.stringify(latestSnapshot, null, 2) }}</pre>
        </div>
      </DialogContent>
    </Dialog>

    <!-- Diagnostic Snapshot History Dialog -->
    <Dialog :open="isHistoryModalOpen" @update:open="isHistoryModalOpen = $event">
      <DialogContent :show-close="false" class="max-w-3xl bg-card border-border text-foreground p-0 overflow-hidden rounded-lg shadow-2xl">
        <DialogHeader class="p-5 border-b border-border bg-muted/30 flex flex-row items-center justify-between">
          <div class="flex items-center gap-2.5">
            <History class="size-5 text-indigo-600 dark:text-indigo-400" />
            <div>
              <DialogTitle class="text-base font-bold text-foreground">Historical Diagnostic Snapshots</DialogTitle>
              <DialogDescription class="text-xs text-muted-foreground">
                Audit trail for node {{ controller?.hostname || controller?.name }}
              </DialogDescription>
            </div>
          </div>
          <Button
            size="icon"
            variant="ghost"
            class="h-8 w-8 text-muted-foreground hover:text-foreground rounded-lg cursor-pointer"
            @click="isHistoryModalOpen = false"
          >
            <X class="size-4" />
          </Button>
        </DialogHeader>
        <div class="p-5 max-h-[480px] overflow-y-auto space-y-2">
          <div v-if="isLoadingHistory" class="p-8 text-center text-muted-foreground text-xs flex items-center justify-center gap-2">
            <Loader2 class="size-4 animate-spin text-indigo-500" />
            <span>Loading historical snapshots...</span>
          </div>
          <div v-else-if="snapshotHistory.length === 0" class="p-8 text-center text-muted-foreground text-xs">
            No diagnostic snapshots recorded yet for this controller.
          </div>
          <div
            v-for="s in snapshotHistory"
            :key="s.id"
            class="p-3.5 rounded-lg bg-muted/30 border border-border hover:border-border/80 flex flex-col sm:flex-row sm:items-center justify-between gap-3 transition-colors"
          >
            <div class="space-y-1">
              <div class="flex items-center gap-2">
                <span class="text-xs font-semibold text-foreground font-mono">{{ formatDateTime(s.capturedAtUtc) }}</span>
                <Badge variant="outline" class="text-2xs font-mono border-indigo-500/30 text-indigo-600 dark:text-indigo-400 bg-indigo-500/10">
                  SHA-256: {{ s.payloadHashSha256.substring(0, 10) }}...
                </Badge>
              </div>
              <div class="text-2xs text-muted-foreground flex items-center gap-3">
                <span>By: {{ s.capturedByUserName || s.capturedByUserId }}</span>
                <span>Size: {{ Math.round((s.payloadSizeBytes || 0) / 1024) }} KB</span>
              </div>
            </div>
            <div class="flex items-center gap-2 self-end sm:self-auto">
              <Button
                size="sm"
                variant="outline"
                class="h-7 text-xs border-border bg-card text-foreground hover:bg-muted"
                @click="downloadSnapshot(s)"
              >
                <Download class="size-3 mr-1 text-emerald-600 dark:text-emerald-400" />
                Export
              </Button>
            </div>
          </div>
        </div>
      </DialogContent>
    </Dialog>
  </div>
</template>
