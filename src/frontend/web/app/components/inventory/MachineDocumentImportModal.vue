<script setup lang="ts">
import { ref, computed, watch } from 'vue'
import {
  X,
  Bot,
  Sparkles,
  Layers,
  CheckCircle2,
  AlertTriangle,
  FolderTree,
  Eye,
  Loader2,
  Search
} from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { Label } from '@/components/ui/label'
import type { MachineDocumentImportPayload, MachineDocumentImportResult, MachineImportAction } from '~/types/inventory'
import { usePartsInventory } from '~/composables/usePartsInventory'

/**
 * Machine document import (ChatGPT / LLM JSON, BOM text) into the backend inventory, in two steps:
 * a dry run (`dryRun: true`) previews what the backend would create, update or leave unchanged for
 * the machine and each part; only then the import itself. The target is an existing machine (searched
 * by name, identifier or external id and sent as `machineId`; one without an external id adopts the
 * one entered here) or a new machine. The backend matches parts by external id (the BFF derives stable
 * part ids from the document), so importing the same document again updates instead of duplicating.
 */

const props = defineProps<{
  open: boolean
}>()

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (e: 'imported', result: MachineDocumentImportResult): void
}>()

const { indexedFields, fetchIndexedFields } = usePartsInventory()

type TargetMode = 'existing' | 'new'
type KnownMachine = { id: string; name: string; externalId?: string | null }

/** Matches shown at once in the machine search. */
const MAX_MACHINE_MATCHES = 8

const targetMode = ref<TargetMode>('existing')
const machineQuery = ref('')
const selectedMachineId = ref<string | null>(null)
/** External id for a picked machine that has none yet (it adopts it), or for a new machine. */
const externalIdInput = ref('')
const newMachineName = ref('')

const knownMachines = computed(() => (indexedFields.value.machines || []) as KnownMachine[])
const selectedMachine = computed(() => knownMachines.value.find(m => m.id === selectedMachineId.value) ?? null)
const machineMatches = computed(() => {
  const q = machineQuery.value.trim().toLowerCase()
  const list = q
    ? knownMachines.value.filter(m => [m.name, m.externalId, m.id].some(v => v && v.toLowerCase().includes(q)))
    : knownMachines.value
  return list.slice(0, MAX_MACHINE_MATCHES)
})

const pickMachine = (m: KnownMachine) => {
  selectedMachineId.value = m.id
  // A machine created in Heimdall has no external id: suggest its identifier; the backend stores it on the machine.
  externalIdInput.value = m.externalId || m.name
}

const setMode = (mode: TargetMode) => {
  targetMode.value = mode
  selectedMachineId.value = null
  externalIdInput.value = ''
}

watch(() => props.open, async (isOpen) => {
  if (isOpen) await fetchIndexedFields()
}, { immediate: true })

const SAMPLE_CHATGPT_RESPONSE = `\`\`\`json
[
  {
    "name": "Beckhoff C6030 Ultra-Compact Industrial PC",
    "category": "Hardware",
    "manufacturer": "Beckhoff Automation",
    "modelNumber": "C6030-0060",
    "serialNumber": "SN-IPC-6030-9912",
    "quantity": 1,
    "location": "Cabinet A1 - DIN Rail 3",
    "childComponents": [
      {
        "name": "TwinCAT 3 NC PTP PLC Runtime (Level 50)",
        "category": "Software",
        "manufacturer": "Beckhoff Automation",
        "version": "3.1.4026"
      },
      {
        "name": "Innodisk 240GB 3ME4 Industrial SSD",
        "category": "Hardware",
        "manufacturer": "Innodisk"
      },
      {
        "name": "Beckhoff FC1100 Dual PCI-E EtherCAT Master",
        "category": "Hardware",
        "manufacturer": "Beckhoff Automation"
      }
    ]
  },
  {
    "name": "Festo CPX Modular Valve Terminal 16-Station",
    "category": "Hardware",
    "manufacturer": "Festo",
    "modelNumber": "CPX-M-FB36",
    "serialNumber": "SN-FESTO-CPX-882",
    "quantity": 1,
    "location": "Pneumatics Enclosure P1"
  },
  {
    "name": "Cognex In-Sight 8402M Ultra-Fast Vision Camera",
    "category": "Hardware",
    "manufacturer": "Cognex",
    "modelNumber": "IS8402M",
    "serialNumber": "SN-CGNX-8402-55",
    "quantity": 1,
    "location": "Optical Inspection Station OP30"
  }
]
\`\`\``

const rawContent = ref(SAMPLE_CHATGPT_RESPONSE)
const isBusy = ref(false)
const errorMessage = ref<string | null>(null)
/** The dry run of exactly the current input; cleared whenever the input changes. */
const preview = ref<MachineDocumentImportResult | null>(null)

const loadSample = () => {
  rawContent.value = SAMPLE_CHATGPT_RESPONSE
}

// Live parsing feedback (the BFF parses again for the import itself).
const parsedPreview = computed<any[]>(() => {
  const trimmed = rawContent.value.trim()
  if (!trimmed) return []
  const jsonMatch = trimmed.match(/```(?:json)?\s*([\s\S]*?)\s*```/) || [null, trimmed]
  const candidate = (jsonMatch[1] || trimmed).trim()
  try {
    const parsed = JSON.parse(candidate)
    const list = Array.isArray(parsed) ? parsed : (parsed.items || parsed.components || parsed.parts || [parsed])
    return Array.isArray(list) ? list : []
  } catch {
    // BOM text lines: name | manufacturer | quantity | location
    return trimmed.split('\n')
      .map(l => l.trim())
      .filter(l => l && !l.startsWith('#') && !l.startsWith('```'))
      .map(l => l.split(/[|;,]/).map(s => s.trim()))
      .filter(([name, manufacturer]) => name && manufacturer)
      .map(([name, manufacturer]) => ({ name, manufacturer }))
  }
})

const childrenOf = (item: any): any[] => {
  const c = item?.childComponents ?? item?.children ?? item?.components
  return Array.isArray(c) ? c : []
}

const totalExtractedCount = computed(() =>
  parsedPreview.value.reduce((n, item) => n + 1 + childrenOf(item).length, 0)
)

const targetMachine = computed(() => {
  const externalId = externalIdInput.value.trim()
  if (targetMode.value === 'existing') {
    const m = selectedMachine.value
    // name '' keeps the machine's own name.
    return m && externalId ? { machineId: m.id, externalId, name: '' } : null
  }
  const name = newMachineName.value.trim()
  return externalId && name ? { externalId, name } : null
})

const canPreview = computed(() => !!targetMachine.value && parsedPreview.value.length > 0 && !isBusy.value)

// A preview is only valid for the input it was made from.
watch([rawContent, targetMode, selectedMachineId, externalIdInput, newMachineName], () => { preview.value = null })

const payload = (dryRun: boolean): MachineDocumentImportPayload => ({
  machine: targetMachine.value!,
  source: 'chatgpt',
  rawContent: rawContent.value,
  dryRun
})

const errorText = (err: any) => {
  const data = err?.data?.data
  return [err?.data?.statusMessage || err?.statusMessage || err?.message, data?.details].filter(Boolean).join(': ') || 'The machine import failed.'
}

const handlePreview = async () => {
  if (!canPreview.value) return
  isBusy.value = true
  errorMessage.value = null
  try {
    preview.value = await $fetch<MachineDocumentImportResult>('/api/inventory/machine-import', { method: 'POST', body: payload(true) })
  } catch (err: any) {
    errorMessage.value = errorText(err)
  } finally {
    isBusy.value = false
  }
}

const handleImport = async () => {
  if (!preview.value || !targetMachine.value) return
  isBusy.value = true
  errorMessage.value = null
  try {
    const res = await $fetch<MachineDocumentImportResult>('/api/inventory/machine-import', { method: 'POST', body: payload(false) })
    emit('imported', res)
    emit('update:open', false)
    preview.value = null
  } catch (err: any) {
    errorMessage.value = errorText(err)
  } finally {
    isBusy.value = false
  }
}

const previewMachine = computed(() => preview.value?.machines?.[0] ?? null)
/** Which machine the import goes into, as the dry run decided it. */
const targetSummary = computed(() => {
  const m = previewMachine.value
  if (!m) return ''
  if (!m.matchedBy) return 'New machine: it is created with this external id.'
  const how = m.matchedBy === 'MachineId' ? 'Existing machine (selected)' : 'Existing machine (found by external id)'
  return m.externalIdAdopted ? `${how}: it takes the external id ${m.externalId}.` : `${how}.`
})
const changeCount = computed(() => {
  const p = preview.value
  return p ? p.machinesCreated + p.machinesUpdated + p.partsCreated + p.partsUpdated : 0
})

const actionClass = (action: MachineImportAction | string) =>
  action === 'Create'
    ? 'bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border-emerald-500/30'
    : action === 'Update'
      ? 'bg-amber-500/10 text-amber-700 dark:text-amber-400 border-amber-500/30'
      : 'bg-muted text-muted-foreground border-border'
</script>

<template>
  <div v-if="open" class="fixed inset-y-0 right-0 z-40 w-full max-w-2xl bg-card border-l border-border shadow-2xl flex flex-col animate-in slide-in-from-right duration-200">
    <!-- Header -->
    <div class="flex items-center justify-between px-6 py-4 border-b border-border bg-muted/30">
      <div class="flex items-center gap-3">
        <div class="p-2 rounded-lg bg-emerald-500/10 border border-emerald-500/20 text-emerald-600 dark:text-emerald-400">
          <Bot class="size-5" />
        </div>
        <div>
          <div class="flex items-center gap-2">
            <h2 class="text-base font-semibold text-foreground">
              Machine Document Import (AI / ChatGPT)
            </h2>
            <span class="px-2 py-0.5 rounded text-[10px] font-mono bg-emerald-500/10 text-emerald-600 border border-emerald-500/20">
              ChatGPT JSON & BOM
            </span>
          </div>
          <p class="text-xs text-muted-foreground mt-0.5">
            Import a machine's parts (with modular sub-components) from vendor documents and LLM BOM transcripts; preview first
          </p>
        </div>
      </div>
      <button
        type="button"
        @click="emit('update:open', false)"
        class="p-1 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
        aria-label="Close machine import"
      >
        <X class="size-5" />
      </button>
    </div>

    <!-- Body Content -->
    <div class="p-6 overflow-y-auto flex-1 space-y-4 custom-scrollbar">
      <!-- Target machine: an existing one (by id) or a new one (by external id) -->
      <div class="space-y-2 pb-3 border-b border-border">
        <div class="flex items-center justify-between gap-2">
          <Label class="text-xs font-semibold text-foreground flex items-center gap-1.5">
            <Layers class="size-3.5 text-primary" />
            <span>Target Machine</span>
          </Label>
          <div class="inline-flex rounded-md border border-border p-0.5 text-[11px]" role="radiogroup" aria-label="Target machine">
            <button
              v-for="mode in (['existing', 'new'] as const)"
              :key="mode"
              type="button"
              role="radio"
              :aria-checked="targetMode === mode"
              :data-testid="`machine-import-mode-${mode}`"
              class="px-2.5 py-1 rounded cursor-pointer"
              :class="targetMode === mode ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
              @click="setMode(mode)"
            >
              {{ mode === 'existing' ? 'Existing machine' : 'New machine' }}
            </button>
          </div>
        </div>

        <template v-if="targetMode === 'existing'">
          <div v-if="selectedMachine" class="flex items-center justify-between gap-2 p-2 rounded-md bg-muted/40 border border-border text-xs" data-testid="machine-import-selected">
            <div class="min-w-0">
              <div class="font-semibold text-foreground truncate">{{ selectedMachine.name }}</div>
              <div class="text-[10px] font-mono text-muted-foreground truncate">
                {{ selectedMachine.externalId ? `external id ${selectedMachine.externalId}` : 'no external id yet: it takes the one below' }}
              </div>
            </div>
            <Button type="button" variant="ghost" size="sm" class="h-6 text-[11px] cursor-pointer" @click="selectedMachineId = null">Change</Button>
          </div>
          <template v-else>
            <div class="relative">
              <Search class="size-3.5 absolute left-2.5 top-1/2 -translate-y-1/2 text-muted-foreground" />
              <input
                v-model="machineQuery"
                data-testid="machine-import-search"
                placeholder="Search machines by name, identifier or external id"
                class="w-full h-8 pl-8 pr-2.5 rounded-md bg-background border border-border text-xs"
              />
            </div>
            <ul class="max-h-44 overflow-y-auto custom-scrollbar space-y-1">
              <li v-for="m in machineMatches" :key="m.id">
                <button
                  type="button"
                  data-testid="machine-import-match"
                  class="w-full flex items-center justify-between gap-2 px-2 py-1.5 rounded-md border border-border/60 bg-card hover:bg-muted text-left text-xs cursor-pointer"
                  @click="pickMachine(m)"
                >
                  <span class="truncate text-foreground">{{ m.name }}</span>
                  <span class="text-[10px] font-mono text-muted-foreground shrink-0">{{ m.externalId || 'no external id' }}</span>
                </button>
              </li>
              <li v-if="machineMatches.length === 0" class="text-[11px] text-muted-foreground italic px-1">No machine matches "{{ machineQuery }}".</li>
            </ul>
          </template>
          <input
            v-if="selectedMachine && !selectedMachine.externalId"
            v-model="externalIdInput"
            data-testid="machine-import-external-id"
            placeholder="External id (ERP / source system), e.g. ERP-4711"
            class="w-full h-8 px-2.5 rounded-md bg-background border border-border text-xs font-mono"
          />
        </template>

        <div v-else class="grid grid-cols-2 gap-2">
          <input
            v-model="externalIdInput"
            data-testid="machine-import-external-id"
            placeholder="External id (ERP / source system), e.g. ERP-4711"
            class="h-8 px-2.5 rounded-md bg-background border border-border text-xs font-mono"
          />
          <input
            v-model="newMachineName"
            data-testid="machine-import-name"
            placeholder="Machine name"
            class="h-8 px-2.5 rounded-md bg-background border border-border text-xs"
          />
        </div>
        <p class="text-[11px] text-muted-foreground">
          Parts are matched by external id: importing the same document into the same machine again updates its parts instead of duplicating them.
          A machine without an external id keeps the one entered here, so later imports find it by that id.
        </p>
      </div>

      <!-- ChatGPT Input Area -->
      <div class="space-y-2">
        <div class="flex items-center justify-between">
          <Label class="text-xs font-semibold text-foreground flex items-center gap-1.5">
            <Sparkles class="size-3.5 text-amber-500" />
            <span>ChatGPT / LLM Response Transcript</span>
          </Label>
          <Button
            type="button"
            variant="ghost"
            size="sm"
            @click="loadSample"
            class="h-6 text-[11px] text-primary hover:text-primary/80 cursor-pointer"
          >
            Load Sample IPC & BOM
          </Button>
        </div>

        <textarea
          v-model="rawContent"
          rows="8"
          class="w-full p-3 font-mono text-xs rounded-lg bg-background border border-border text-foreground focus:outline-hidden focus:ring-1 focus:ring-primary custom-scrollbar"
          placeholder="Paste ChatGPT output, a JSON parts list or BOM lines (name | manufacturer | quantity | location)..."
        />
      </div>

      <!-- Step 1 feedback: parsed tree -->
      <div v-if="parsedPreview.length > 0 && !preview" class="p-3.5 rounded-lg bg-muted/30 border border-border space-y-2.5">
        <div class="flex items-center justify-between text-xs">
          <div class="flex items-center gap-2 font-semibold text-foreground">
            <FolderTree class="size-4 text-primary" />
            <span>Parsed Asset Tree Preview ({{ totalExtractedCount }} total items)</span>
          </div>
        </div>

        <div class="space-y-2 max-h-48 overflow-y-auto custom-scrollbar">
          <div
            v-for="(item, idx) in parsedPreview"
            :key="idx"
            class="p-2 rounded-md bg-card border border-border/80 text-xs space-y-1"
          >
            <div class="flex items-center justify-between">
              <span class="font-semibold text-foreground">{{ item.name }}</span>
              <span class="font-mono text-[10px] px-1.5 py-0.5 rounded bg-muted text-muted-foreground">
                {{ item.category || 'Hardware' }} · {{ item.manufacturer || 'OEM' }}
              </span>
            </div>
            <div
              v-if="childrenOf(item).length > 0"
              class="ml-4 pl-2 border-l-2 border-primary/40 space-y-1 pt-1"
            >
              <div class="text-[10px] font-semibold text-primary">
                ↳ Split Modular Child Components ({{ childrenOf(item).length }}):
              </div>
              <div
                v-for="(child, cIdx) in childrenOf(item)"
                :key="cIdx"
                class="flex items-center justify-between text-[11px] text-muted-foreground"
              >
                <span>• {{ child.name }}</span>
                <span class="font-mono text-[10px]">{{ child.category || 'Hardware' }}</span>
              </div>
            </div>
          </div>
        </div>
      </div>

      <!-- Step 2: dry-run result from the backend -->
      <div v-if="preview && previewMachine" class="p-3.5 rounded-lg bg-muted/30 border border-border space-y-2.5" data-testid="machine-import-preview">
        <div class="flex items-center justify-between text-xs gap-2">
          <div class="flex items-center gap-2 font-semibold text-foreground">
            <Eye class="size-4 text-primary" />
            <span>Import Preview (dry run, nothing written)</span>
          </div>
          <span class="text-[11px] font-mono text-muted-foreground">
            {{ preview.partsCreated }} new · {{ preview.partsUpdated }} updated · {{ preview.partsUnchanged }} unchanged
          </span>
        </div>

        <div class="flex items-center justify-between p-2 rounded-md bg-card border border-border/80 text-xs">
          <div class="min-w-0">
            <div class="font-semibold text-foreground truncate">{{ previewMachine.name }}</div>
            <div class="text-[10px] font-mono text-muted-foreground truncate">{{ previewMachine.externalId }}</div>
            <div class="text-[10px] text-muted-foreground" data-testid="machine-import-target-summary">{{ targetSummary }}</div>
          </div>
          <span class="text-[10px] font-bold uppercase px-1.5 py-0.5 rounded border" :class="actionClass(previewMachine.action)" data-testid="machine-import-machine-action">
            {{ previewMachine.action }}
          </span>
        </div>

        <ul class="space-y-1 max-h-64 overflow-y-auto custom-scrollbar">
          <li
            v-for="part in previewMachine.parts"
            :key="part.externalId"
            class="flex items-center justify-between gap-2 p-1.5 rounded-md bg-card border border-border/60 text-[11px]"
            :class="part.parentExternalId ? 'ml-5' : ''"
            data-testid="machine-import-part"
          >
            <div class="min-w-0">
              <div class="text-foreground truncate">
                <span v-if="part.parentExternalId" class="text-primary">↳ </span>{{ part.name }}
                <span class="text-muted-foreground font-mono text-[10px]">· {{ part.category }}</span>
              </div>
              <div class="text-[10px] font-mono text-muted-foreground truncate" :title="part.externalId">{{ part.externalId }}</div>
            </div>
            <span class="text-[10px] font-bold uppercase px-1.5 py-0.5 rounded border shrink-0" :class="actionClass(part.action)">
              {{ part.action }}
            </span>
          </li>
        </ul>
        <p v-if="changeCount === 0" class="text-[11px] text-muted-foreground italic">
          Everything is already up to date; importing changes nothing.
        </p>
      </div>

      <!-- Error Banner -->
      <div v-if="errorMessage" class="p-3 rounded-lg bg-destructive/10 border border-destructive/20 text-destructive text-xs flex items-start gap-2 whitespace-pre-line">
        <AlertTriangle class="size-4 shrink-0 mt-0.5" />
        <span>{{ errorMessage }}</span>
      </div>
    </div>

    <!-- Footer -->
    <div class="flex items-center justify-end gap-3 px-6 py-4 border-t border-border bg-muted/20">
      <Button
        type="button"
        variant="outline"
        size="sm"
        @click="preview ? (preview = null) : emit('update:open', false)"
        class="text-xs h-8 cursor-pointer"
      >
        {{ preview ? 'Back' : 'Cancel' }}
      </Button>
      <Button
        v-if="!preview"
        type="button"
        size="sm"
        :disabled="!canPreview"
        @click="handlePreview"
        class="text-xs h-8 gap-1.5 cursor-pointer disabled:opacity-50"
        data-testid="machine-import-preview-button"
      >
        <Loader2 v-if="isBusy" class="size-3.5 animate-spin" />
        <Eye v-else class="size-3.5" />
        <span>Preview Import ({{ totalExtractedCount }} parts)</span>
      </Button>
      <Button
        v-else
        type="button"
        size="sm"
        :disabled="isBusy"
        @click="handleImport"
        class="bg-emerald-600 hover:bg-emerald-700 text-white text-xs h-8 gap-1.5 cursor-pointer disabled:opacity-50"
        data-testid="machine-import-confirm"
      >
        <Loader2 v-if="isBusy" class="size-3.5 animate-spin" />
        <CheckCircle2 v-else class="size-3.5" />
        <span>Import ({{ changeCount }} changes)</span>
      </Button>
    </div>
  </div>
</template>
