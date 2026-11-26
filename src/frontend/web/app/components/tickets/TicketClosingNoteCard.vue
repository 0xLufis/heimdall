<script setup lang="ts">
import { computed, ref } from 'vue'
import { ClipboardCheck, Pencil } from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Button } from '~/components/ui/button'
import ClosingNoteForm from '~/components/tickets/ClosingNoteForm.vue'
import type { ClosingNoteDraft, TicketClosingNote } from '~/types/maintenance'
import { apiV1, apiV1Url } from '~/utils/apiV1'
import { CLOSING_NOTE_PARTS, amendRequestBody, closingNoteDraftOf, closingNoteProblems, isFreeTextOnly } from '~/utils/closingNote'
import { formatDateTime } from '~/utils/dateFormat'
import { fetchErrorMessage } from '~/utils/fetchError'

/**
 * A ticket's closing note on its page: the four parts as a structured block, the technician's own note, and who wrote
 * it when. A legacy note (free text only: an old resolution summary, a Lua or machine close) is shown as the original
 * note with the four parts still to be written. *Edit* (whoever may work the ticket, also on a closed ticket) fills
 * or amends the parts through `PATCH /api/v1/tickets/{id}/closing-note`; Issue and Immediate action cannot be cleared.
 */
const props = withDefaults(defineProps<{
  ticketId: string
  note: TicketClosingNote | null | undefined
  canEdit?: boolean
}>(), { canEdit: true })

const emit = defineEmits<{ changed: [ticket: unknown] }>()

const editing = ref(false)
const draft = ref<ClosingNoteDraft>(closingNoteDraftOf(props.note))
const saving = ref(false)
const saveError = ref('')

const legacy = computed(() => isFreeTextOnly(props.note))
const problems = computed(() => closingNoteProblems(draft.value, 'amend', props.note))
const changes = computed(() => amendRequestBody(draft.value, props.note))
const missing = computed(() => CLOSING_NOTE_PARTS.filter(p => !props.note?.[p.key]).map(p => p.label))

function startEdit() {
  draft.value = closingNoteDraftOf(props.note)
  saveError.value = ''
  editing.value = true
}

async function save() {
  if (Object.keys(problems.value).length > 0 || Object.keys(changes.value).length === 0 || saving.value) return
  saving.value = true
  saveError.value = ''
  try {
    const ticket = await apiV1(apiV1Url`tickets/${props.ticketId}/closing-note`, { method: 'PATCH', body: changes.value })
    editing.value = false
    toast.success('Closing note saved.')
    emit('changed', ticket)
  } catch (caught) {
    saveError.value = fetchErrorMessage(caught, 'The closing note could not be saved.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <section class="rounded-lg border border-emerald-500/30 bg-emerald-500/5 p-4 space-y-3" aria-labelledby="closing-note-heading" data-testid="ticket-closing-note">
    <div class="flex flex-wrap items-center gap-2">
      <h2 id="closing-note-heading" class="text-sm font-semibold flex items-center gap-1.5">
        <ClipboardCheck class="size-4 text-emerald-600 dark:text-emerald-400" aria-hidden="true" />
        Closing note
      </h2>
      <span v-if="note?.source === 'Converted'" class="text-2xs rounded border border-border px-1.5 py-0.5 text-muted-foreground" data-testid="closing-note-provenance">
        Converted from the technician's note{{ note.reviewed ? ', reviewed' : ', not reviewed' }}
      </span>
      <span v-if="note?.recordedBy || note?.recordedAt" class="text-xs text-muted-foreground">
        {{ note?.recordedBy ? `by ${note.recordedBy}` : '' }}{{ note?.recordedAt ? ` · ${formatDateTime(note.recordedAt)}` : '' }}
      </span>
      <Button v-if="canEdit && note && !editing" variant="outline" size="sm" class="ml-auto h-7 text-xs gap-1" data-testid="closing-note-edit" @click="startEdit">
        <Pencil class="size-3" aria-hidden="true" /> {{ missing.length ? 'Complete' : 'Edit' }}
      </Button>
    </div>

    <p v-if="!note" class="text-xs text-muted-foreground">No closing note was recorded.</p>

    <template v-else-if="!editing">
      <p v-if="legacy" class="text-xs text-muted-foreground" data-testid="closing-note-legacy">
        Recorded as free text only (before structured closing notes, or by a script or machine). Issue and immediate action are not filled in yet.
      </p>
      <dl v-else class="grid gap-3 sm:grid-cols-2">
        <div v-for="part in CLOSING_NOTE_PARTS" :key="part.key" :data-testid="`closing-note-show-${part.key}`">
          <dt class="text-2xs font-semibold uppercase tracking-wide text-muted-foreground">{{ part.label }}</dt>
          <dd class="text-sm whitespace-pre-wrap" :class="note[part.key] ? 'text-foreground' : 'text-muted-foreground italic'">{{ note[part.key] || 'Not recorded yet' }}</dd>
        </div>
      </dl>
      <div v-if="note.freeText" data-testid="closing-note-show-freeText">
        <p class="text-2xs font-semibold uppercase tracking-wide text-muted-foreground">{{ legacy ? 'Original note' : "Technician's note" }}</p>
        <p class="text-sm whitespace-pre-wrap text-foreground">{{ note.freeText }}</p>
      </div>
    </template>

    <template v-else>
      <ClosingNoteForm v-model="draft" mode="amend" :note="note" :disabled="saving" show-problems :id-prefix="`closing-note-${ticketId}`" />
      <p v-if="saveError" class="text-xs text-destructive" role="alert">{{ saveError }}</p>
      <div class="flex justify-end gap-2">
        <Button variant="ghost" size="sm" :disabled="saving" @click="editing = false">Cancel</Button>
        <Button
          size="sm"
          :disabled="saving || Object.keys(problems).length > 0 || Object.keys(changes).length === 0"
          data-testid="closing-note-save"
          @click="save"
        >
          Save closing note
        </Button>
      </div>
    </template>
  </section>
</template>
