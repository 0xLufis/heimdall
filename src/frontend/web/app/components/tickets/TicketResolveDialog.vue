<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { CheckCircle2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import ClosingNoteForm from '~/components/tickets/ClosingNoteForm.vue'
import type { ClosingNoteDraft } from '~/types/maintenance'
import { apiV1, apiV1Url } from '~/utils/apiV1'
import { closingNoteProblems, emptyClosingNoteDraft, resolveRequestBody } from '~/utils/closingNote'
import { fetchErrorMessage } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * Resolving a ticket: the closing note (Issue and Immediate action required, Root cause, Long-term action and the
 * technician's own note optional), sent with `POST /api/v1/tickets/{id}/resolve`, which also moves the ticket to
 * Resolved. Every place that resolves a ticket (ticket page, kanban, list, side panel, drawer, workbench) opens this
 * dialog: a bare status change to Resolved is refused by the server. Emits `resolved` with the backend's ticket.
 */
const props = defineProps<{
  open: boolean
  /** The ticket to resolve (`null` closes the dialog). */
  ticket: { id: string, ticketNumber?: string | null, title?: string | null } | null
}>()

const emit = defineEmits<{ 'update:open': [open: boolean]; resolved: [ticket: unknown] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const draft = ref<ClosingNoteDraft>(emptyClosingNoteDraft())
/** Problems show once something was typed (an empty dialog only has its Confirm disabled). */
const dirty = computed(() => Object.values(draft.value).some(v => v.trim() !== ''))
const submitting = ref(false)
const submitError = ref('')

watch(() => [props.open, props.ticket?.id] as const, ([open]) => {
  if (!open) return
  draft.value = emptyClosingNoteDraft()
  submitError.value = ''
})

const invalid = computed(() => Object.keys(closingNoteProblems(draft.value, 'resolve')).length > 0)

async function submit() {
  if (!props.ticket || invalid.value || submitting.value) return
  submitting.value = true
  submitError.value = ''
  try {
    const ticket = await apiV1(apiV1Url`tickets/${props.ticket.id}/resolve`, { method: 'POST', body: resolveRequestBody(draft.value) })
    emit('resolved', ticket)
    emit('update:open', false)
  } catch (caught) {
    submitError.value = fetchErrorMessage(caught, t('tickets.resolve.failed'))
  } finally {
    submitting.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="sm:max-w-lg" data-testid="ticket-resolve-dialog">
      <DialogHeader>
        <DialogTitle class="flex items-center gap-2">
          <CheckCircle2 class="size-4 text-emerald-600 dark:text-emerald-400" aria-hidden="true" />
          {{ ticket?.ticketNumber ? t('tickets.resolve.title', { number: ticket.ticketNumber }) : t('tickets.resolve.titleNoNumber') }}
        </DialogTitle>
        <DialogDescription>
          {{ ticket?.title ? `${ticket.title}. ` : '' }}{{ t('tickets.resolve.description') }}
        </DialogDescription>
      </DialogHeader>
      <ClosingNoteForm v-model="draft" mode="resolve" :disabled="submitting" :show-problems="dirty" id-prefix="ticket-resolve" />
      <p v-if="submitError" class="text-xs text-destructive" role="alert">{{ submitError }}</p>
      <DialogFooter>
        <Button variant="ghost" size="sm" :disabled="submitting" @click="emit('update:open', false)">{{ t('common.actions.cancel') }}</Button>
        <Button
          size="sm"
          class="bg-emerald-600 hover:bg-emerald-500 text-white font-semibold"
          :disabled="invalid || submitting"
          data-testid="ticket-confirm-resolve"
          @click="submit"
        >
          {{ t('tickets.resolve.confirm') }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
