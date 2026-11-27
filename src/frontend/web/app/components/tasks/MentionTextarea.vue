<script setup lang="ts">
/**
 * A textarea for task descriptions and comments with the mention picker: typing `@` and at least two characters
 * lists matching people, tickets, stations, parts, tasks, controllers and groups (`GET /api/v1/tasks/mention-targets`,
 * debounced), kind chips narrow the list, ArrowUp / ArrowDown move, Enter or Tab inserts the candidate's token
 * (`@[label](kind:id)`), Escape closes. Ctrl / Cmd + Enter emits `submit`.
 */
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { Loader2 } from 'lucide-vue-next'
import { ChipGroup } from '~/components/ui/chip'
import { fetchErrorMessage } from '~/utils/fetchError'
import { MENTION_KINDS, activeMentionQuery, insertMention, mentionKindLabel } from '~/utils/taskMentions'
import { useAppI18n } from '~/composables/useAppI18n'
import { taskBoardApi, type MentionCandidate, type MentionKind } from '~/utils/taskTracking'

defineOptions({ inheritAttrs: false })

const props = withDefaults(defineProps<{
  modelValue: string
  rows?: number
  placeholder?: string
  id?: string
  ariaLabel?: string
  disabled?: boolean
  class?: string
  /** Milliseconds to wait after the last keystroke before asking the server. */
  debounceMs?: number
}>(), { rows: 4, placeholder: '', id: undefined, ariaLabel: undefined, disabled: false, class: '', debounceMs: 250 })
const emit = defineEmits<{ 'update:modelValue': [value: string]; submit: [] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const textarea = ref<HTMLTextAreaElement | null>(null)
const active = ref<{ start: number; query: string } | null>(null)
/** The `@` the user dismissed with Escape: the picker stays closed for it. */
const dismissedAt = ref<number | null>(null)
const kind = ref<MentionKind | ''>('')
const candidates = ref<MentionCandidate[]>([])
const loading = ref(false)
const error = ref<string | null>(null)
const highlighted = ref(0)
const listId = `mention-picker-${Math.random().toString(36).slice(2, 9)}`

const KIND_OPTIONS = computed(() => [{ value: '', label: t('tasks.mentions.all') }, ...MENTION_KINDS.map(k => ({ value: k, label: mentionKindLabel(k, true) }))])
const open = computed(() => !!active.value && dismissedAt.value !== active.value.start && !props.disabled)
const tooShort = computed(() => (active.value?.query.trim().length ?? 0) < 2)

let timer: ReturnType<typeof setTimeout> | null = null
let sequence = 0

function track() {
  const el = textarea.value
  if (!el) return
  const next = activeMentionQuery(el.value, el.selectionStart ?? el.value.length)
  if (!next || next.start !== active.value?.start) dismissedAt.value = null
  active.value = next
}

function schedule() {
  if (timer) clearTimeout(timer)
  const query = active.value?.query.trim() ?? ''
  if (!open.value || query.length < 2) {
    candidates.value = []
    loading.value = false
    return
  }
  loading.value = true
  timer = setTimeout(() => { void search(query) }, props.debounceMs)
}

async function search(query: string) {
  const mine = ++sequence
  try {
    const found = await taskBoardApi.mentionTargets(query, kind.value ? [kind.value] : undefined, kind.value ? 10 : 5)
    if (mine !== sequence) return
    candidates.value = found
    error.value = null
    highlighted.value = 0
  } catch (err) {
    if (mine !== sequence) return
    candidates.value = []
    error.value = fetchErrorMessage(err, t('tasks.mentions.searchFailed'))
  } finally {
    if (mine === sequence) loading.value = false
  }
}

watch(() => [active.value?.query, active.value?.start, kind.value, dismissedAt.value], schedule)
onBeforeUnmount(() => { if (timer) clearTimeout(timer) })

function onInput(event: Event) {
  emit('update:modelValue', (event.target as HTMLTextAreaElement).value)
  track()
}

async function pick(candidate: MentionCandidate) {
  const el = textarea.value
  const current = active.value
  if (!el || !current) return
  const caret = el.selectionStart ?? el.value.length
  const next = insertMention(el.value, current.start, caret, candidate.token)
  emit('update:modelValue', next.text)
  active.value = null
  candidates.value = []
  await nextTick()
  el.focus()
  el.setSelectionRange(next.caret, next.caret)
}

function onKeydown(event: KeyboardEvent) {
  if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') {
    event.preventDefault()
    emit('submit')
    return
  }
  if (!open.value) return
  const count = candidates.value.length
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    dismissedAt.value = active.value?.start ?? null
  } else if (event.key === 'ArrowDown' && count) {
    event.preventDefault()
    highlighted.value = (highlighted.value + 1) % count
  } else if (event.key === 'ArrowUp' && count) {
    event.preventDefault()
    highlighted.value = (highlighted.value - 1 + count) % count
  } else if ((event.key === 'Enter' || event.key === 'Tab') && count) {
    event.preventDefault()
    void pick(candidates.value[highlighted.value]!)
  }
}

function onBlur(event: FocusEvent) {
  // Focus moving into the picker (a kind chip) keeps it open; anywhere else closes it.
  const into = event.relatedTarget as Node | null
  if (into && picker.value?.contains(into)) return
  active.value = null
}
const picker = ref<HTMLElement | null>(null)

const optionId = (i: number) => `${listId}-${i}`
</script>

<template>
  <div class="relative" :class="props.class">
    <textarea
      v-bind="$attrs"
      :id="id"
      ref="textarea"
      :value="modelValue"
      :rows="rows"
      :placeholder="placeholder"
      :aria-label="ariaLabel"
      :disabled="disabled"
      role="combobox"
      aria-autocomplete="list"
      :aria-expanded="open"
      :aria-controls="listId"
      :aria-activedescendant="open && candidates.length ? optionId(highlighted) : undefined"
      class="w-full rounded-md border border-border bg-background px-3 py-2 text-sm focus-visible:outline-2 focus-visible:outline-ring"
      @input="onInput"
      @keydown="onKeydown"
      @keyup="(e) => { if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(e.key)) track() }"
      @click="track"
      @blur="onBlur"
    />
    <div
      v-if="open"
      ref="picker"
      class="absolute left-0 right-0 top-full z-50 mt-1 max-h-80 overflow-y-auto rounded-md border border-border bg-popover p-1 text-popover-foreground shadow-md"
      data-testid="mention-picker"
      @mousedown.prevent
    >
      <ChipGroup v-model="kind" :options="KIND_OPTIONS" size="sm" :aria-label="t('tasks.mentions.kindLabel')" class="px-1 pb-1" data-testid="mention-kinds" />
      <p v-if="tooShort" class="px-2 py-1.5 text-xs text-muted-foreground">{{ t('tasks.mentions.tooShort') }}</p>
      <p v-else-if="error" class="px-2 py-1.5 text-xs text-rose-600 dark:text-rose-400">{{ error }}</p>
      <p v-else-if="loading && !candidates.length" class="flex items-center gap-1.5 px-2 py-1.5 text-xs text-muted-foreground"><Loader2 class="size-3 animate-spin" />{{ t('tasks.mentions.searching') }}</p>
      <p v-else-if="!candidates.length" class="px-2 py-1.5 text-xs text-muted-foreground">{{ t('tasks.mentions.nothingFound', { query: active?.query ?? '' }) }}</p>
      <ul :id="listId" role="listbox" :aria-label="t('tasks.mentions.listLabel', { query: active?.query ?? '' })">
        <li
          v-for="(c, i) in candidates"
          :id="optionId(i)"
          :key="`${c.kind}:${c.id}`"
          role="option"
          :aria-selected="i === highlighted"
          class="flex cursor-pointer items-baseline gap-2 rounded px-2 py-1.5 text-sm"
          :class="i === highlighted ? 'bg-accent text-accent-foreground' : 'hover:bg-muted'"
          :data-testid="`mention-option-${c.kind}-${c.id}`"
          @mouseenter="highlighted = i"
          @click="pick(c)"
        >
          <span class="shrink-0 text-2xs font-semibold uppercase text-muted-foreground w-24 truncate">{{ mentionKindLabel(c.kind) }}</span>
          <span class="min-w-0 flex-1 truncate">{{ c.label }}</span>
          <span v-if="c.detail" class="truncate text-xs text-muted-foreground max-w-[40%]">{{ c.detail }}</span>
        </li>
      </ul>
    </div>
  </div>
</template>
