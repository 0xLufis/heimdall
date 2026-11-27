<script setup lang="ts">
/**
 * Assignee picker of a board task: the people of the task's organisation from the user directory (searchable), the
 * task's current free-text assignee as an option of its own, and any typed text as free text. `v-model` is the picker
 * value of `utils/taskAssignee` ('' unassigned, a user id, `text:<name>`); turn it into the write with `assigneeChange`.
 */
import { computed } from 'vue'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { useTaskAssignees } from '~/composables/useTaskAssignees'
import { assigneeOptions } from '~/utils/taskAssignee'
import { useAppI18n } from '~/composables/useAppI18n'
import type { TaskBoardTask } from '~/utils/taskTracking'

defineOptions({ inheritAttrs: false })

const props = withDefaults(defineProps<{
  modelValue: string
  /** Offers the members of this organisation (null: anyone). */
  organizationId?: string | null
  /** The task's stored assignee, kept as an option. */
  current?: Pick<TaskBoardTask, 'assignee' | 'assigneeUserId'> | null
  size?: 'sm' | 'md'
  ariaLabel?: string
  class?: string
}>(), { organizationId: null, current: null, size: 'md', ariaLabel: undefined, class: '' })
const emit = defineEmits<{ 'update:modelValue': [value: string] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const { users, error } = useTaskAssignees()
const options = computed(() => assigneeOptions(users.value, props.organizationId, props.current))
</script>

<template>
  <SearchableSelect
    v-bind="$attrs"
    :model-value="modelValue"
    :options="options"
    :size="size"
    :class="props.class"
    allow-custom
    clearable
    empty-value=""
    :placeholder="t('tasks.words.unassigned')"
    :search-placeholder="t('tasks.assignee.searchPlaceholder')"
    :empty-message="error ?? t('tasks.assignee.noMatch')"
    :aria-label="ariaLabel ?? t('tasks.words.assignee')"
    @update:model-value="emit('update:modelValue', String($event ?? ''))"
  />
</template>
