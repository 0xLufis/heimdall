<script setup lang="ts">
/**
 * Decision on a Lua access request: approve (note, optional expiry), reject, revoke a grant or
 * withdraw one's own pending request. One dialog; `action` picks the wording and the fields.
 *
 * Props: open (v-model:open), request, action 'approve' | 'reject' | 'revoke' | 'cancel'.
 * Emits `done` with the updated request.
 */
import { computed, ref, watch } from 'vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { useLuaAccess } from '~/composables/useLuaAccess'
import { fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import { rightLabel, scopeLabel } from '~/utils/lua/access'
import type { LuaAccessRequest } from '~/types/lua'

export type LuaAccessAction = 'approve' | 'reject' | 'revoke' | 'cancel'

const props = defineProps<{ open: boolean; request: LuaAccessRequest | null; action: LuaAccessAction }>()
const emit = defineEmits<{ 'update:open': [value: boolean]; done: [request: LuaAccessRequest] }>()

const api = useLuaAccess()
const note = ref('')
const expiry = ref<'none' | '7' | '30' | '90' | 'date'>('none')
const expiryDate = ref('')
const busy = ref(false)
const error = ref('')

const EXPIRY_OPTIONS = [
  { value: 'none', label: 'No expiry' },
  { value: '7', label: '7 days' },
  { value: '30', label: '30 days' },
  { value: '90', label: '90 days' },
  { value: 'date', label: 'Until…' }
] as const

watch(() => [props.open, props.request?.id, props.action], () => {
  if (!props.open) return
  note.value = ''
  expiry.value = 'none'
  expiryDate.value = ''
  error.value = ''
}, { immediate: true })

const COPY = {
  approve: { title: 'Approve access', confirm: 'Approve', noteLabel: 'Note (optional)', destructive: false },
  reject: { title: 'Reject request', confirm: 'Reject', noteLabel: 'Reason (optional)', destructive: true },
  revoke: { title: 'Revoke grant', confirm: 'Revoke', noteLabel: 'Reason (optional)', destructive: true },
  cancel: { title: 'Withdraw request', confirm: 'Withdraw', noteLabel: '', destructive: true }
} as const
const copy = computed(() => COPY[props.action])

/** The chosen expiry as an ISO instant, null for none; undefined while a date is required but missing or past. */
const expiresAt = computed<string | null | undefined>(() => {
  if (props.action !== 'approve' || expiry.value === 'none') return null
  if (expiry.value === 'date') {
    if (!expiryDate.value) return undefined
    const at = new Date(expiryDate.value)
    return Number.isNaN(at.getTime()) || at.getTime() <= Date.now() ? undefined : at.toISOString()
  }
  return new Date(Date.now() + Number(expiry.value) * 86_400_000).toISOString()
})
const expiryProblem = computed(() => (expiresAt.value === undefined ? 'Pick a date and time in the future.' : ''))

async function confirm() {
  if (!props.request || busy.value || expiryProblem.value) return
  busy.value = true
  error.value = ''
  try {
    const id = props.request.id
    const text = note.value.trim() || undefined
    const updated = props.action === 'approve' ? await api.approve(id, { note: text, expiresAt: expiresAt.value ?? null })
      : props.action === 'reject' ? await api.reject(id, { note: text })
        : props.action === 'revoke' ? await api.revoke(id, { note: text })
          : await api.cancel(id)
    emit('done', updated)
    emit('update:open', false)
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'The request could not be changed.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="sm:max-w-lg" :role="copy.destructive ? 'alertdialog' : 'dialog'" data-testid="lua-access-decision-dialog" :data-action="action">
      <DialogHeader>
        <DialogTitle>{{ copy.title }}</DialogTitle>
        <DialogDescription v-if="request">
          {{ rightLabel(request.right) }} ({{ request.right }}) for “{{ request.scriptName }}”. {{ scopeLabel(request.organizationId) }}.
        </DialogDescription>
      </DialogHeader>

      <div v-if="request" class="space-y-4">
        <div class="rounded-md border border-border bg-muted/30 px-3 py-2 text-xs">
          <p class="text-muted-foreground">Requested by {{ request.requestedByName || request.requestedByUserId }} on {{ formatDateTime(request.requestedAt) }}</p>
          <p class="mt-1 text-[13px] text-foreground whitespace-pre-wrap [overflow-wrap:anywhere]">{{ request.reason }}</p>
        </div>

        <p v-if="action === 'approve'" class="text-xs text-muted-foreground">
          The grant lets this script make these writes although its run-as user may not. It applies to the script as it is now: any edit of the source invalidates it.
        </p>
        <p v-else-if="action === 'revoke'" class="text-xs text-muted-foreground">The script's next run no longer has this right; writes that need it are refused.</p>
        <p v-else-if="action === 'cancel'" class="text-xs text-muted-foreground">The request is closed without a decision. You can file a new one later.</p>

        <div v-if="action === 'approve'" class="space-y-1.5">
          <p id="lua-access-expiry-label" class="text-xs font-medium text-foreground">Expiry</p>
          <SegmentedControl v-model="expiry" :options="EXPIRY_OPTIONS" aria-label="Expiry" size="sm" data-testid="access-expiry" />
          <div v-if="expiry === 'date'" class="space-y-1">
            <Input v-model="expiryDate" type="datetime-local" aria-label="Expires at" class="h-9 text-[13px] w-full sm:w-64" data-testid="access-expiry-date" />
            <p v-if="expiryProblem" class="text-xs text-rose-700 dark:text-rose-300">{{ expiryProblem }}</p>
          </div>
        </div>

        <div v-if="copy.noteLabel" class="space-y-1.5">
          <label for="lua-access-note" class="text-xs font-medium text-foreground">{{ copy.noteLabel }}</label>
          <textarea
            id="lua-access-note"
            v-model="note"
            rows="3"
            maxlength="2000"
            class="w-full rounded-md border border-input bg-background px-3 py-2 text-[13px] text-foreground outline-none focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring/50 dark:bg-input/30"
            data-testid="access-note"
          />
        </div>

        <p v-if="error" class="rounded-md border border-rose-600/40 bg-rose-500/10 px-3 py-2 text-xs text-rose-800 dark:text-rose-300" role="alert" data-testid="access-decision-error">{{ error }}</p>
      </div>

      <DialogFooter class="gap-2">
        <Button type="button" variant="outline" size="sm" :disabled="busy" @click="emit('update:open', false)">Close</Button>
        <Button type="button" size="sm" :variant="copy.destructive ? 'destructive' : 'default'" :disabled="busy || !!expiryProblem" data-testid="access-decision-confirm" @click="confirm">
          {{ busy ? 'Working…' : copy.confirm }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
