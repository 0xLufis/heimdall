<script setup lang="ts">
/**
 * History as a vertical timeline, newest first: a time column, a rail with one mark per entry and
 * the entry's text. Use it for service journals, lifecycle reports and audit trails.
 *
 * Props
 *  - entries  `{ id?, at, title, detail?, actor?, kind?, tone?, to? }[]`
 *             at: ISO timestamp (or Date); kind: short category word shown as a tag;
 *             tone: 'ok' | 'warn' | 'bad' | 'info' | 'neutral' colours the mark (status only);
 *             to: route the title links to
 *  - empty    text when there are no entries
 * Slot `entry` ({ entry }) replaces the text block of an entry.
 */
import type { RouteLocationRaw } from 'vue-router'
import type { StatusTone } from './StatusBadge.vue'
import { formatDateTime, relativeTimeLabel } from '~/utils/dateFormat'
import { useAppI18n } from '~/composables/useAppI18n'

export interface TimelineEntry {
  id?: string | number
  at: string | Date | null | undefined
  title: string
  detail?: string | null
  actor?: string | null
  kind?: string | null
  tone?: StatusTone
  to?: RouteLocationRaw | null
}

withDefaults(defineProps<{ entries: readonly TimelineEntry[]; empty?: string }>(), { empty: '' })
// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const MARK: Record<StatusTone, string> = {
  ok: 'bg-emerald-500', warn: 'bg-amber-500', bad: 'bg-rose-500', info: 'bg-sky-500', neutral: 'bg-muted-foreground/50'
}
</script>

<template>
  <p v-if="entries.length === 0" class="text-sm text-muted-foreground px-4 py-6 text-center">{{ empty || t('common.state.noHistory') }}</p>
  <ol v-else class="relative" data-timeline>
    <li
      v-for="(entry, index) in entries"
      :key="entry.id ?? index"
      class="grid grid-cols-[0.75rem_minmax(0,1fr)] sm:grid-cols-[8.5rem_0.75rem_minmax(0,1fr)] gap-x-3 px-4"
    >
      <time
        v-if="entry.at"
        :datetime="typeof entry.at === 'string' ? entry.at : entry.at.toISOString()"
        :title="formatDateTime(entry.at)"
        class="hidden sm:block py-2.5 text-xs text-muted-foreground tabular-nums text-right"
      >{{ formatDateTime(entry.at) }}</time>
      <span v-else class="hidden sm:block" />
      <span class="relative flex justify-center" aria-hidden="true">
        <span class="absolute inset-y-0 w-px bg-border" :class="[index === 0 ? 'top-4' : '', index === entries.length - 1 ? 'bottom-auto h-4' : '']" />
        <span class="relative mt-[0.9rem] size-2 rounded-full ring-2 ring-card" :class="MARK[entry.tone ?? 'neutral']" />
      </span>
      <div class="py-2.5 min-w-0">
        <slot name="entry" :entry="entry">
          <p class="text-sm text-foreground break-words">
            <NuxtLink v-if="entry.to" :to="entry.to" class="hover:underline">{{ entry.title }}</NuxtLink>
            <template v-else>{{ entry.title }}</template>
          </p>
          <p v-if="entry.detail" class="text-xs text-muted-foreground mt-0.5 break-words">{{ entry.detail }}</p>
          <p class="text-xs text-muted-foreground mt-0.5 flex flex-wrap gap-x-2">
            <span v-if="entry.kind" class="font-medium">{{ entry.kind }}</span>
            <span v-if="entry.actor">{{ entry.actor }}</span>
            <span v-if="entry.at" class="sm:hidden tabular-nums">{{ relativeTimeLabel(typeof entry.at === 'string' ? entry.at : entry.at.toISOString()) }}</span>
          </p>
        </slot>
      </div>
    </li>
  </ol>
</template>
