<script setup lang="ts">
/**
 * The comment thread of a board task (oldest first): each comment with its author, time, "edited" mark and its
 * mentions as links; add one (with the @ mention picker), and edit or delete those the server marks `canEdit`
 * (the author or a comment moderator). `reload()` re-reads the thread (live updates); `count` reports its size.
 */
import { onMounted, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { MessageSquare, Pencil, Trash2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import PageSection from '~/components/common/PageSection.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import MentionText from '~/components/tasks/MentionText.vue'
import MentionTextarea from '~/components/tasks/MentionTextarea.vue'
import TaskAssigneeAvatar from '~/components/tasks/TaskAssigneeAvatar.vue'
import { formatDateTime } from '~/utils/dateFormat'
import { fetchErrorMessage } from '~/utils/fetchError'
import { unresolvedSummary } from '~/utils/taskMentions'
import { taskBoardApi, type TaskComment } from '~/utils/taskTracking'
import { useAppI18n } from '~/composables/useAppI18n'

const props = defineProps<{ taskId: string }>()
const emit = defineEmits<{ count: [count: number] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const MAX_LENGTH = 10000
const comments = ref<TaskComment[]>([])
const loading = ref(false)
const loadError = ref<string | null>(null)
const draft = ref('')
const posting = ref(false)
const editingId = ref<string | null>(null)
const editText = ref('')
const saving = ref(false)
const deleting = ref<TaskComment | null>(null)

const setComments = (list: TaskComment[]) => {
  comments.value = list
  emit('count', list.length)
}

async function reload() {
  loading.value = true
  try {
    setComments(await taskBoardApi.comments(props.taskId))
    loadError.value = null
  } catch (err) {
    loadError.value = fetchErrorMessage(err, t('tasks.comments.loadFailed'))
  } finally {
    loading.value = false
  }
}
defineExpose({ reload })
onMounted(reload)
watch(() => props.taskId, () => { editingId.value = null; void reload() })

async function post() {
  const body = draft.value.trim()
  if (!body || posting.value) return
  posting.value = true
  try {
    const created = await taskBoardApi.addComment(props.taskId, body)
    setComments([...comments.value.filter(c => c.id !== created.id), created])
    draft.value = ''
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.comments.addFailed')))
  } finally {
    posting.value = false
  }
}

function startEdit(comment: TaskComment) {
  editingId.value = comment.id
  editText.value = comment.body
}

async function saveEdit(comment: TaskComment) {
  const body = editText.value.trim()
  if (!body || saving.value) return
  saving.value = true
  try {
    const updated = await taskBoardApi.editComment(props.taskId, comment.id, body)
    setComments(comments.value.map(c => (c.id === updated.id ? updated : c)))
    editingId.value = null
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.comments.saveFailed')))
  } finally {
    saving.value = false
  }
}

async function remove() {
  const comment = deleting.value
  if (!comment) return
  try {
    await taskBoardApi.removeComment(props.taskId, comment.id)
    setComments(comments.value.filter(c => c.id !== comment.id))
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.comments.deleteFailed')))
  } finally {
    deleting.value = null
  }
}
</script>

<template>
  <PageSection :title="t('tasks.comments.title')" :count="comments.length" data-testid="task-comments">
    <div class="space-y-4 p-4">
      <p v-if="loadError" class="text-sm text-rose-600 dark:text-rose-400">{{ loadError }} <button type="button" class="underline" @click="reload">{{ t('tasks.comments.retry') }}</button></p>
      <p v-else-if="!loading && comments.length === 0" class="text-sm text-muted-foreground">{{ t('tasks.comments.empty') }}</p>

      <ol class="space-y-3">
        <li v-for="c in comments" :key="c.id" class="rounded-md border border-border bg-background p-3 space-y-1.5" :data-testid="`task-comment-${c.id}`">
          <div class="flex flex-wrap items-center justify-between gap-2 text-xs text-muted-foreground">
            <span class="flex items-center gap-1.5">
              <TaskAssigneeAvatar v-if="c.authorName" :name="c.authorName" size="sm" />
              <span class="font-medium text-foreground">{{ c.authorName || t('tasks.comments.unknownAuthor') }}</span>
              <span>{{ formatDateTime(c.createdAt) }}</span>
              <span v-if="c.editedAt" :title="t('tasks.comments.editedTitle', { time: formatDateTime(c.editedAt) })" data-testid="task-comment-edited">{{ t('tasks.comments.edited', { time: formatDateTime(c.editedAt) }) }}</span>
            </span>
            <span v-if="c.canEdit && editingId !== c.id" class="flex items-center gap-1">
              <Button variant="ghost" size="sm" class="h-6 gap-1 px-1.5 text-xs" :data-testid="`task-comment-edit-${c.id}`" @click="startEdit(c)"><Pencil class="size-3" />{{ t('common.actions.edit') }}</Button>
              <Button variant="ghost" size="sm" class="h-6 gap-1 px-1.5 text-xs text-rose-600" :data-testid="`task-comment-delete-${c.id}`" @click="deleting = c"><Trash2 class="size-3" />{{ t('common.actions.delete') }}</Button>
            </span>
          </div>
          <template v-if="editingId === c.id">
            <MentionTextarea v-model="editText" :rows="3" :aria-label="t('tasks.comments.editLabel')" :data-testid="`task-comment-input-${c.id}`" @submit="saveEdit(c)" />
            <div class="flex justify-end gap-2">
              <Button variant="ghost" size="sm" class="h-7 text-xs" @click="editingId = null">{{ t('common.actions.cancel') }}</Button>
              <Button size="sm" class="h-7 text-xs" :disabled="saving || !editText.trim() || editText.length > MAX_LENGTH" :data-testid="`task-comment-save-${c.id}`" @click="saveEdit(c)">{{ t('common.actions.save') }}</Button>
            </div>
          </template>
          <template v-else>
            <MentionText :text="c.body" :mentions="c.mentions" class="text-sm" />
            <p v-if="unresolvedSummary(c.unresolvedMentions)" class="text-2xs text-muted-foreground">{{ unresolvedSummary(c.unresolvedMentions) }}</p>
          </template>
        </li>
      </ol>

      <form class="space-y-2" data-testid="task-comment-form" @submit.prevent="post">
        <MentionTextarea
          v-model="draft"
          :rows="3"
          :placeholder="t('tasks.comments.placeholder')"
          :aria-label="t('tasks.comments.newLabel')"
          data-testid="task-comment-input"
          @submit="post"
        />
        <div class="flex items-center justify-between gap-2">
          <span class="text-2xs text-muted-foreground" :class="draft.length > MAX_LENGTH ? 'text-rose-600' : ''">
            {{ draft.length > MAX_LENGTH ? t('tasks.comments.tooLong', { length: draft.length, max: MAX_LENGTH }) : t('tasks.comments.sendHint') }}
          </span>
          <Button type="submit" size="sm" class="h-8 gap-1.5 text-xs" :disabled="posting || !draft.trim() || draft.length > MAX_LENGTH" data-testid="task-comment-submit">
            <MessageSquare class="size-3.5" />{{ posting ? t('tasks.comments.sending') : t('tasks.comments.comment') }}
          </Button>
        </div>
      </form>
    </div>

    <ConfirmActionDialog
      :open="!!deleting"
      :title="t('tasks.comments.deleteTitle')"
      :description="t('tasks.comments.deleteText')"
      :confirm-label="t('common.actions.delete')"
      @update:open="(v: boolean) => { if (!v) deleting = null }"
      @confirm="remove"
    />
  </PageSection>
</template>
