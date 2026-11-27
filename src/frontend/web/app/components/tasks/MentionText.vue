<script setup lang="ts">
/**
 * A task description or comment with its mentions: resolved ones as chips linking to the target (`MentionChip`),
 * unresolved tokens as muted text without a link, inline / fenced code literally. Built from text nodes and
 * components only (`utils/taskMentions` segments), never `v-html`, so user text cannot inject markup.
 */
import { computed } from 'vue'
import MentionChip from '~/components/tasks/MentionChip.vue'
import { mentionSegments } from '~/utils/taskMentions'
import { useAppI18n } from '~/composables/useAppI18n'
import type { TaskMention } from '~/utils/taskTracking'

const props = withDefaults(defineProps<{ text: string | null | undefined; mentions?: readonly TaskMention[]; empty?: string }>(), { mentions: () => [], empty: '' })
// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const segments = computed(() => mentionSegments(props.text, props.mentions))
</script>

<template>
  <div class="whitespace-pre-wrap break-words" data-testid="mention-text">
    <template v-if="segments.length === 0"><span class="text-muted-foreground">{{ empty }}</span></template>
    <template v-for="(segment, i) in segments" :key="i">
      <template v-if="segment.type === 'text'">{{ segment.text }}</template>
      <pre v-else-if="segment.type === 'code' && segment.block" class="my-1 overflow-x-auto rounded bg-muted px-2 py-1 font-mono text-xs">{{ segment.text }}</pre>
      <code v-else-if="segment.type === 'code'" class="rounded bg-muted px-1 font-mono text-[0.9em]">{{ segment.text }}</code>
      <MentionChip v-else-if="segment.type === 'mention'" :kind="segment.kind" :id="segment.id" :label="segment.label" />
      <span
        v-else
        class="text-muted-foreground"
        :title="t('tasks.mentions.unresolvedTitle', { ref: `${segment.kind}:${segment.id}` })"
        data-mention-unresolved
      >@{{ segment.label }}</span>
    </template>
  </div>
</template>
