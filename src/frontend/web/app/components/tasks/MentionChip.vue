<script setup lang="ts">
/**
 * One resolved mention: the target's kind icon and current name, linking to its page. Its right-click menu (global
 * context menu) adds "Show tasks mentioning this" (the board filtered with `mentions=kind:id`).
 */
import { computed } from 'vue'
import { useRouter } from 'vue-router'
import { Cpu, Factory, Layers, ListTodo, Package, Ticket, User, Users } from 'lucide-vue-next'
import { vCtx } from '~/utils/contextMenuDirective'
import { mentionContext, mentionHref, mentionKindLabel, tasksMentioningPath } from '~/utils/taskMentions'
import { useAppI18n } from '~/composables/useAppI18n'
import type { MentionKind } from '~/utils/taskTracking'

const props = defineProps<{ kind: MentionKind; id: string; label: string }>()
const router = useRouter()
// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const ICONS = { user: User, ticket: Ticket, machine: Factory, part: Package, task: ListTodo, client: Cpu, 'machine-group': Layers, 'personnel-group': Users } as const
const icon = computed(() => ICONS[props.kind] ?? ListTodo)
const href = computed(() => mentionHref(props.kind, props.id))
const context = computed(() => mentionContext(props.kind, props.id, props.label, () => { void router.push(tasksMentioningPath(props.kind, props.id)) }))
</script>

<template>
  <NuxtLink
    v-ctx="context"
    :to="href"
    class="inline-flex max-w-full items-center gap-1 rounded border border-primary/30 bg-primary/5 px-1 py-px align-baseline text-[0.95em] font-medium text-foreground no-underline hover:border-primary hover:bg-primary/10"
    :title="t('tasks.mentions.chipTitle', { kind: mentionKindLabel(kind), label })"
    :data-mention="`${kind}:${id}`"
  ><component :is="icon" class="size-3 shrink-0 text-muted-foreground" aria-hidden="true" /><span class="sr-only">{{ mentionKindLabel(kind) }}:</span><span class="truncate">{{ label }}</span></NuxtLink>
</template>
