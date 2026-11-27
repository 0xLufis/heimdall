<script setup lang="ts">
import { computed } from 'vue'
import type { ClosingNoteDraft, TicketClosingNote } from '~/types/maintenance'
import { CLOSING_NOTE_FIELD_MAX, CLOSING_NOTE_FREE_TEXT_MAX, CLOSING_NOTE_PARTS, closingNotePartHint, closingNotePartLabel, closingNoteProblems } from '~/utils/closingNote'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

/**
 * The one form for a ticket's closing note: Issue and Immediate action (required to resolve), Root cause and
 * Long-term action (optional, can follow later), and the technician's own free-text note, kept as written. The
 * resolve dialog and the closing-note card's edit both use it, so a later "propose from free text" action has one
 * draft to fill (`v-model`; docs/architecture/SYSTEM_ARCHITECTURE.md 2.8.1). The parent saves; the form only shows
 * what the server would refuse (`closingNoteProblems`) once `showProblems` is set.
 */
const props = withDefaults(defineProps<{
  /** `resolve`: Issue and Immediate action required; `amend`: they cannot be cleared once the note has them. */
  mode: 'resolve' | 'amend'
  /** The stored note (amend mode). */
  note?: TicketClosingNote | null
  disabled?: boolean
  /** Show the problems under the fields (after a save attempt). */
  showProblems?: boolean
  /** Prefix of the field ids (several forms on one page). */
  idPrefix?: string
}>(), { note: null, disabled: false, showProblems: false, idPrefix: 'closing-note' })

const draft = defineModel<ClosingNoteDraft>({ required: true })

const problems = computed(() => closingNoteProblems(draft.value, props.mode, props.note))
const isRequired = (key: keyof ClosingNoteDraft, required: boolean) => required && (props.mode === 'resolve' || !!props.note?.[key])

function update(key: keyof ClosingNoteDraft, value: string) {
  draft.value = { ...draft.value, [key]: value }
}
</script>

<template>
  <div class="space-y-3" data-testid="closing-note-form">
    <div v-for="part in CLOSING_NOTE_PARTS" :key="part.key">
      <label :for="`${idPrefix}-${part.key}`" class="block text-xs font-semibold text-foreground mb-1">
        {{ closingNotePartLabel(part.key) }}
        <span v-if="isRequired(part.key, part.required)" class="text-destructive" aria-hidden="true">*</span>
        <span v-else class="font-normal text-muted-foreground">{{ t('tickets.closingNote.optional') }}</span>
      </label>
      <textarea
        :id="`${idPrefix}-${part.key}`"
        :value="draft[part.key]"
        :aria-required="isRequired(part.key, part.required) ? 'true' : undefined"
        :aria-invalid="showProblems && problems[part.key] ? 'true' : undefined"
        :aria-describedby="`${idPrefix}-${part.key}-hint`"
        :maxlength="CLOSING_NOTE_FIELD_MAX"
        :disabled="disabled"
        :data-testid="`closing-note-${part.key}`"
        rows="2"
        class="w-full bg-background border border-border rounded-md p-2 text-sm text-foreground focus-visible:outline-2 focus-visible:outline-ring disabled:opacity-60"
        @input="update(part.key, ($event.target as HTMLTextAreaElement).value)"
      />
      <p :id="`${idPrefix}-${part.key}-hint`" class="text-2xs" :class="showProblems && problems[part.key] ? 'text-destructive' : 'text-muted-foreground'">
        {{ showProblems && problems[part.key] ? problems[part.key] : closingNotePartHint(part.key) }}
      </p>
    </div>
    <div>
      <label :for="`${idPrefix}-freeText`" class="block text-xs font-semibold text-foreground mb-1">
        {{ t('tickets.closingNote.technicianNote') }} <span class="font-normal text-muted-foreground">{{ t('tickets.closingNote.technicianNoteHint') }}</span>
      </label>
      <textarea
        :id="`${idPrefix}-freeText`"
        :value="draft.freeText"
        :maxlength="CLOSING_NOTE_FREE_TEXT_MAX"
        :disabled="disabled"
        :aria-invalid="showProblems && problems.freeText ? 'true' : undefined"
        data-testid="closing-note-freeText"
        rows="3"
        class="w-full bg-background border border-border rounded-md p-2 text-sm text-foreground focus-visible:outline-2 focus-visible:outline-ring disabled:opacity-60"
        @input="update('freeText', ($event.target as HTMLTextAreaElement).value)"
      />
      <p v-if="showProblems && problems.freeText" class="text-2xs text-destructive">{{ problems.freeText }}</p>
    </div>
  </div>
</template>
