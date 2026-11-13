<script setup lang="ts">
import { ref } from 'vue'
import type { IndustrialController } from '~/types/domain'
import { Dialog, DialogContent, DialogHeader, DialogTitle, DialogDescription } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import RbacButton from '~/components/common/RbacButton.vue'
import { Input } from '~/components/ui/input'
import { Terminal, ShieldCheck, Loader2, X } from 'lucide-vue-next'
import { describeAgentCommandError } from '~/utils/agentCommandErrors'

const props = defineProps<{
  controller: IndustrialController | null
  open: boolean
}>()

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (e: 'submitted'): void
}>()

const commandType = ref<'UPDATE_CONFIG' | 'FILE_CHECK'>('UPDATE_CONFIG')
const samplingInterval = ref(30)
const filePath = ref('C:\\TwinCAT\\3.1\\Boot\\CurrentConfig.xml')
const isSubmitting = ref(false)
const successMessage = ref('')
const errorMessage = ref('')

const handleQueueCommand = async () => {
  if (!props.controller) return
  isSubmitting.value = true
  successMessage.value = ''
  errorMessage.value = ''

  try {
    // The backend signs every queued command; the client sends only the command itself.
    const base = `/api/proxy/AgentCommand/${encodeURIComponent(props.controller.id)}`
    if (commandType.value === 'UPDATE_CONFIG') {
      await $fetch(`${base}/update-config`, {
        method: 'POST',
        body: { config: { SamplingIntervalSeconds: samplingInterval.value } }
      })
    } else {
      // file-check takes the path as a bare JSON string.
      await $fetch(`${base}/file-check`, {
        method: 'POST',
        body: JSON.stringify(filePath.value),
        headers: { 'Content-Type': 'application/json' }
      })
    }

    successMessage.value = 'Command queued; the backend signs it for agent dispatch.'
    setTimeout(() => {
      emit('submitted')
      emit('update:open', false)
    }, 1500)
  } catch (err: any) {
    errorMessage.value = describeAgentCommandError(err, 'Failed to queue command. Please verify network connectivity and permissions.')
  } finally {
    isSubmitting.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent v-if="controller" :show-close="false" class="max-w-lg bg-card border-border text-card-foreground p-0 overflow-hidden rounded-3xl shadow-2xl">
      <DialogHeader class="bg-muted/40 p-8 border-b border-border flex flex-row items-center justify-between">
        <div class="flex items-center gap-3">
          <div class="p-3 bg-primary/10 text-primary rounded-2xl border border-primary/20">
            <Terminal class="w-6 h-6" />
          </div>
          <div>
            <DialogTitle class="text-xl font-black uppercase text-foreground">Queue Edge Command</DialogTitle>
            <DialogDescription class="text-xs text-muted-foreground font-bold uppercase tracking-wider mt-0.5">
              Target Node: {{ controller.hostname || controller.name }}
            </DialogDescription>
          </div>
        </div>
        <button
          type="button"
          @click="emit('update:open', false)"
          class="p-2 rounded-xl text-muted-foreground hover:text-foreground hover:bg-muted/80 transition-colors cursor-pointer"
          title="Close modal"
        >
          <X class="w-5 h-5" />
        </button>
      </DialogHeader>

      <form @submit.prevent="handleQueueCommand" class="p-8 space-y-6">
        <div class="space-y-2">
          <label class="text-[10px] font-black text-muted-foreground uppercase tracking-widest">Command Type</label>
          <div class="grid grid-cols-2 gap-2">
            <Button
              type="button"
              variant="outline"
              @click="commandType = 'UPDATE_CONFIG'"
              :class="commandType === 'UPDATE_CONFIG' ? 'bg-primary text-primary-foreground border-primary' : 'bg-card border-border text-muted-foreground hover:text-foreground'"
              class="rounded-xl h-11 text-xs font-bold uppercase tracking-wider"
            >
              Update Config
            </Button>
            <Button
              type="button"
              variant="outline"
              @click="commandType = 'FILE_CHECK'"
              :class="commandType === 'FILE_CHECK' ? 'bg-primary text-primary-foreground border-primary' : 'bg-card border-border text-muted-foreground hover:text-foreground'"
              class="rounded-xl h-11 text-xs font-bold uppercase tracking-wider"
            >
              File Check
            </Button>
          </div>
        </div>

        <div v-if="commandType === 'UPDATE_CONFIG'" class="space-y-2">
          <label class="text-[10px] font-black text-muted-foreground uppercase tracking-widest">Telemetry Sampling Rate (Seconds)</label>
          <Input
            v-model.number="samplingInterval"
            type="number"
            min="5"
            max="300"
            class="h-12 bg-background border-border rounded-xl text-foreground font-mono font-bold"
          />
        </div>

        <div v-else class="space-y-2">
          <label class="text-[10px] font-black text-muted-foreground uppercase tracking-widest">Target Path on IPC</label>
          <Input
            v-model="filePath"
            type="text"
            class="h-12 bg-background border-border rounded-xl text-foreground font-mono text-xs"
          />
        </div>

        <p class="text-[10px] text-muted-foreground flex items-center gap-1.5">
          <ShieldCheck class="w-3 h-3 text-emerald-600 dark:text-emerald-400" />
          Signed by the Heimdall backend when queued (TISAX ISA 2.1); agents reject unsigned commands.
        </p>

        <div v-if="successMessage" class="p-3 rounded-xl bg-emerald-500/10 border border-emerald-500/30 text-emerald-600 dark:text-emerald-400 text-xs font-bold text-center">
          {{ successMessage }}
        </div>

        <div v-if="errorMessage" class="p-3 rounded-xl bg-destructive/10 border border-destructive/30 text-destructive text-xs font-bold text-center">
          {{ errorMessage }}
        </div>

        <div class="flex justify-end gap-3 pt-4 border-t border-border">
          <Button type="button" variant="ghost" @click="emit('update:open', false)" class="text-muted-foreground hover:text-foreground text-xs font-bold uppercase">
            Cancel
          </Button>
          <RbacButton
            type="submit"
            capability="canExecuteRemote"
            :disabled="isSubmitting"
            class="bg-primary hover:bg-primary/90 text-primary-foreground rounded-xl text-xs font-bold uppercase tracking-wider px-6 h-11"
          >
            <Loader2 v-if="isSubmitting" class="w-4 h-4 mr-2 animate-spin" />
            <span>{{ isSubmitting ? 'Signing...' : 'Queue Command' }}</span>
          </RbacButton>
        </div>
      </form>
    </DialogContent>
  </Dialog>
</template>
