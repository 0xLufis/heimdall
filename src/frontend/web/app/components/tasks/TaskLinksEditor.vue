<script setup lang="ts">
/**
 * Edits what a board task is linked to, from the task's side: its maintenance tickets (link one found by number or
 * title, switch whether the task blocks closing it, unlink), the tasks it waits for ("Blocked by") and the tasks
 * waiting for it ("Blocks"). Used in the board's side panel and on the task page; `sections` picks the parts.
 *
 * Every change is one server call; the server's refusal (loop, duplicate, another organisation, closed ticket,
 * missing right) is shown with its message. The task is then re-read and emitted, so the caller shows the server's
 * state, never a local guess. A ticket link is a `TicketTaskLink` owned by the ticket: the task payload does not
 * carry its id, so unlinking and the blocking switch read the ticket's links first to find it.
 *
 * `readOnlyReason` (a shared task the viewer may not change, `taskReadOnlyReason`): the dependencies are listed
 * without the add and remove actions, and the reason is shown instead; the ticket links stay editable (a ticket
 * link belongs to the ticket).
 */
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { Link2, Lock, Plus, X } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { SearchableSelect } from '~/components/ui/searchable-select'
import SearchableTargetCombobox, { type TargetItem } from '~/components/common/SearchableTargetCombobox.vue'
import { taskPath } from '~/utils/entityLinks'
import { fetchErrorMessage } from '~/utils/fetchError'
import { blockerCandidates } from '~/utils/taskBoardView'
import {
  statusCategoryLabel, taskBoardApi, taskLinksApi,
  type LinkedTicketRef, type TaskBoardTask, type TaskRef
} from '~/utils/taskTracking'

export type TaskLinkSection = 'tickets' | 'blockedBy' | 'blocks'

const props = withDefaults(defineProps<{
  task: TaskBoardTask
  /** The board's tasks: the pickers offer those of the same organisation that are not linked yet. */
  tasks: readonly TaskBoardTask[]
  sections?: readonly TaskLinkSection[]
  /** Why the dependencies cannot be changed here, or null. */
  readOnlyReason?: string | null
}>(), {
  sections: () => ['tickets', 'blockedBy', 'blocks'],
  readOnlyReason: null
})
const emit = defineEmits<{ updated: [task: TaskBoardTask] }>()

const busy = ref(false)
const shows = (section: TaskLinkSection) => props.sections.includes(section)
// A single section sits under its caller's own heading.
const headings = computed(() => props.sections.length > 1)
const dependenciesReadOnly = computed(() => !!props.readOnlyReason && (shows('blockedBy') || shows('blocks')))
const taskRef = (r: TaskRef) => taskPath(r.key || r.id)
const ticketPath = (t: LinkedTicketRef) => `/dashboard/tickets/${encodeURIComponent(t.ticketId)}`

/** Runs one change, then re-reads the task; a failure is shown and changes nothing here. */
async function change(action: () => Promise<unknown>, failure: string, done?: string) {
  busy.value = true
  try {
    await action()
    emit('updated', await taskBoardApi.get(props.task.id))
    if (done) toast.success(done)
  } catch (err) {
    toast.error(fetchErrorMessage(err, failure))
  } finally {
    busy.value = false
  }
}

// ---------------------------------------------------------------- tickets

const ticketQuery = ref('')
const pickedTicket = ref<{ id: string, label: string } | null>(null)
const blocksClosure = ref(true)

/** Tickets by number or title (the mention search, tenant-scoped), without the ones already linked. */
async function searchTickets(query: string): Promise<TargetItem[]> {
  const q = query.trim()
  if (q.length < 2) return []
  const linked = new Set(props.task.linkedTickets.map(t => t.ticketId))
  const found = await taskBoardApi.mentionTargets(q, ['ticket'], 10)
  return found.filter(c => !linked.has(c.id)).map(c => ({ id: c.id, label: c.label, sublabel: c.detail ?? undefined }))
}

function onTicketPicked(item: { id: string, label: string, isCustom?: boolean }) {
  pickedTicket.value = item.isCustom ? null : { id: item.id, label: item.label }
}

function onTicketTyped(value: string) {
  ticketQuery.value = value
  if (pickedTicket.value && pickedTicket.value.label !== value) pickedTicket.value = null
}

async function linkTicket() {
  const ticket = pickedTicket.value
  if (!ticket) return
  await change(
    () => taskLinksApi.add(ticket.id, { keyOrUrl: props.task.taskKey ?? props.task.id, provider: 'heimdall', blocksClosure: blocksClosure.value }),
    'The ticket could not be linked.',
    `Linked to ${ticket.label}.`
  )
  pickedTicket.value = null
  ticketQuery.value = ''
  blocksClosure.value = true
}

/** The ticket's link that points at this task. */
async function linkOf(ticket: LinkedTicketRef) {
  const { links } = await taskLinksApi.list(ticket.ticketId)
  const link = links.find(l => l.provider === 'heimdall' && (l.externalId === props.task.id || l.externalKey === props.task.taskKey))
  if (!link) throw new Error('The link no longer exists; reload the board.')
  return link
}

const unlinkTicket = (ticket: LinkedTicketRef) => change(
  async () => taskLinksApi.remove(ticket.ticketId, (await linkOf(ticket)).id),
  'The ticket could not be unlinked.'
)

const toggleBlocking = (ticket: LinkedTicketRef) => change(
  async () => taskLinksApi.setBlocking(ticket.ticketId, (await linkOf(ticket)).id, !ticket.blocksClosure),
  'The link could not be changed.'
)

// ---------------------------------------------------------------- tasks

const candidates = computed(() => blockerCandidates(props.task, props.tasks)
  .map(t => ({ id: t.id, label: `${t.taskKey ?? 'Task'} · ${t.title}`, sublabel: `${statusCategoryLabel(t.status)}${t.assignee ? ` · ${t.assignee}` : ''}` })))
const pickedBlocker = ref<string | null>(null)
const pickedBlocked = ref<string | null>(null)

async function addBlocker() {
  const id = pickedBlocker.value
  if (!id) return
  await change(() => taskBoardApi.addBlocker(props.task.id, id), 'The blocker could not be added.')
  pickedBlocker.value = null
}

/** The picked task now waits for this one. */
async function addBlocked() {
  const id = pickedBlocked.value
  if (!id) return
  await change(() => taskBoardApi.addBlocker(id, props.task.id), 'The dependency could not be added.')
  pickedBlocked.value = null
}

const removeBlocker = (blocker: TaskRef) => change(() => taskBoardApi.removeBlocker(props.task.id, blocker.id), 'The blocker could not be removed.')
const removeBlocked = (blocked: TaskRef) => change(() => taskBoardApi.removeBlocker(blocked.id, props.task.id), 'The dependency could not be removed.')
</script>

<template>
  <div class="space-y-4 text-xs" data-testid="task-links-editor">
    <p v-if="dependenciesReadOnly" class="flex items-start gap-1.5 text-muted-foreground" data-testid="task-links-read-only">
      <Lock class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" /><span>{{ readOnlyReason }}</span>
    </p>
    <section v-if="shows('tickets')" class="space-y-1.5" data-testid="task-links-tickets">
      <h3 v-if="headings" class="font-semibold text-muted-foreground">Linked tickets</h3>
      <ul v-if="task.linkedTickets.length" class="space-y-1">
        <li v-for="ticket in task.linkedTickets" :key="ticket.ticketId" class="flex items-center gap-1.5 min-w-0" :data-testid="`task-link-ticket-${ticket.ticketNumber ?? ticket.ticketId}`">
          <NuxtLink :to="ticketPath(ticket)" class="min-w-0 flex-1 truncate hover:underline" :title="ticket.title">
            <span class="font-mono text-muted-foreground">{{ ticket.ticketNumber ?? 'Ticket' }}</span> {{ ticket.title }}
            <span class="text-muted-foreground">({{ ticket.status }})</span>
          </NuxtLink>
          <button
            type="button"
            class="shrink-0 inline-flex items-center gap-1 rounded border px-1.5 py-0.5 text-2xs transition-colors disabled:opacity-50"
            :class="ticket.blocksClosure ? 'border-amber-500/40 bg-amber-500/10 text-amber-800 dark:text-amber-300' : 'border-border text-muted-foreground hover:bg-muted'"
            :disabled="busy"
            :aria-pressed="ticket.blocksClosure"
            :title="ticket.blocksClosure ? 'The ticket cannot be closed before this task is done (click to stop blocking)' : 'Does not block closing the ticket (click to block)'"
            :data-testid="`task-link-ticket-blocking-${ticket.ticketNumber ?? ticket.ticketId}`"
            @click="toggleBlocking(ticket)"
          ><Lock class="size-3" aria-hidden="true" />{{ ticket.blocksClosure ? 'Blocks closure' : 'Not blocking' }}</button>
          <Button
            variant="ghost" size="sm" class="h-6 w-6 p-0 shrink-0" :disabled="busy"
            :aria-label="`Unlink ${ticket.ticketNumber ?? ticket.title}`" :title="`Unlink ${ticket.ticketNumber ?? ticket.title}`"
            :data-testid="`task-link-ticket-remove-${ticket.ticketNumber ?? ticket.ticketId}`"
            @click="unlinkTicket(ticket)"
          ><X class="size-3.5" /></Button>
        </li>
      </ul>
      <p v-else class="text-muted-foreground">Not linked to a ticket.</p>
      <div class="flex flex-wrap items-center gap-2" data-testid="task-link-ticket-add">
        <div class="basis-full">
          <SearchableTargetCombobox
            :model-value="ticketQuery"
            placeholder="Link a ticket: number or title…"
            category-label="Tickets"
            :allow-custom="false"
            :query-fn="searchTickets"
            :disabled="busy"
            data-testid="task-link-ticket-picker"
            @update:model-value="onTicketTyped"
            @select="onTicketPicked"
            @clear="pickedTicket = null"
          />
        </div>
        <label class="inline-flex items-center gap-1.5 text-muted-foreground" title="The ticket cannot be closed before this task is done">
          <input v-model="blocksClosure" type="checkbox" class="size-3.5" data-testid="task-link-ticket-blocks">
          Blocks closure
        </label>
        <Button size="sm" class="h-8 gap-1 text-xs" :disabled="!pickedTicket || busy" data-testid="task-link-ticket-submit" @click="linkTicket"><Link2 class="size-3.5" />Link</Button>
      </div>
    </section>

    <section v-if="shows('blockedBy')" class="space-y-1.5" data-testid="task-links-blocked-by">
      <h3 v-if="headings" class="font-semibold text-muted-foreground">Blocked by <span class="font-normal">(has to be done first)</span></h3>
      <ul v-if="task.blockedBy.length" class="space-y-1">
        <li v-for="b in task.blockedBy" :key="b.id" class="flex items-center gap-1.5 min-w-0">
          <NuxtLink :to="taskRef(b)" class="min-w-0 flex-1 truncate hover:underline" :class="b.status === 'Done' ? 'text-muted-foreground line-through' : ''" :title="b.title">
            <span class="font-mono text-muted-foreground">{{ b.key }}</span> {{ b.title }} <span class="text-muted-foreground">({{ statusCategoryLabel(b.status) }})</span>
          </NuxtLink>
          <Button
            v-if="!readOnlyReason"
            variant="ghost" size="sm" class="h-6 w-6 p-0 shrink-0" :disabled="busy"
            :aria-label="`Remove blocker ${b.key ?? b.title}`" :title="`Remove blocker ${b.key ?? b.title}`"
            :data-testid="`task-link-blocker-remove-${b.key}`"
            @click="removeBlocker(b)"
          ><X class="size-3.5" /></Button>
        </li>
      </ul>
      <p v-else-if="readOnlyReason" class="text-muted-foreground">Nothing blocks this task.</p>
      <div v-if="!readOnlyReason" class="flex items-center gap-2">
        <SearchableSelect
          v-model="pickedBlocker" :options="candidates" size="sm" clearable class="min-w-0 flex-1"
          placeholder="Add a blocker…" search-placeholder="Key or title" empty-message="No other task of this organisation"
          aria-label="Task that has to be done first" data-testid="task-link-blocker-picker"
        />
        <Button size="sm" class="h-8 gap-1 text-xs shrink-0" :disabled="!pickedBlocker || busy" data-testid="task-link-blocker-submit" @click="addBlocker"><Plus class="size-3.5" />Add</Button>
      </div>
    </section>

    <section v-if="shows('blocks')" class="space-y-1.5" data-testid="task-links-blocks">
      <h3 v-if="headings" class="font-semibold text-muted-foreground">Blocks <span class="font-normal">(waits for this task)</span></h3>
      <ul v-if="task.blocks.length" class="space-y-1">
        <li v-for="b in task.blocks" :key="b.id" class="flex items-center gap-1.5 min-w-0">
          <NuxtLink :to="taskRef(b)" class="min-w-0 flex-1 truncate hover:underline" :title="b.title">
            <span class="font-mono text-muted-foreground">{{ b.key }}</span> {{ b.title }} <span class="text-muted-foreground">({{ statusCategoryLabel(b.status) }})</span>
          </NuxtLink>
          <Button
            v-if="!readOnlyReason"
            variant="ghost" size="sm" class="h-6 w-6 p-0 shrink-0" :disabled="busy"
            :aria-label="`${b.key ?? b.title} no longer waits for this task`" :title="`${b.key ?? b.title} no longer waits for this task`"
            :data-testid="`task-link-blocked-remove-${b.key}`"
            @click="removeBlocked(b)"
          ><X class="size-3.5" /></Button>
        </li>
      </ul>
      <p v-else-if="readOnlyReason" class="text-muted-foreground">No task waits for this one.</p>
      <div v-if="!readOnlyReason" class="flex items-center gap-2">
        <SearchableSelect
          v-model="pickedBlocked" :options="candidates" size="sm" clearable class="min-w-0 flex-1"
          placeholder="Add a task that waits for this one…" search-placeholder="Key or title" empty-message="No other task of this organisation"
          aria-label="Task that waits for this one" data-testid="task-link-blocked-picker"
        />
        <Button size="sm" class="h-8 gap-1 text-xs shrink-0" :disabled="!pickedBlocked || busy" data-testid="task-link-blocked-submit" @click="addBlocked"><Plus class="size-3.5" />Add</Button>
      </div>
    </section>
  </div>
</template>
