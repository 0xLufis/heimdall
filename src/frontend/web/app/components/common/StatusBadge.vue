<script setup lang="ts">
/**
 * A status as a dot plus its word. Colour is used for status only and never alone: the label
 * always says what the state is.
 *
 * Props
 *  - tone   'ok' | 'warn' | 'bad' | 'info' | 'neutral'
 *  - label  the state in words ("Online", "Maintenance")
 *  - plain  no pill around it (inside table cells)
 */
export type StatusTone = 'ok' | 'warn' | 'bad' | 'info' | 'neutral'

withDefaults(defineProps<{ tone?: StatusTone; label: string; plain?: boolean }>(), { tone: 'neutral', plain: false })

const DOT: Record<StatusTone, string> = {
  ok: 'bg-emerald-500',
  warn: 'bg-amber-500',
  bad: 'bg-rose-500',
  info: 'bg-sky-500',
  neutral: 'bg-muted-foreground/50'
}
const PILL: Record<StatusTone, string> = {
  ok: 'border-emerald-600/30 bg-emerald-500/10 text-emerald-800 dark:text-emerald-300',
  warn: 'border-amber-600/40 bg-amber-500/10 text-amber-900 dark:text-amber-300',
  bad: 'border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300',
  info: 'border-sky-600/30 bg-sky-500/10 text-sky-800 dark:text-sky-200',
  neutral: 'border-border bg-muted/50 text-muted-foreground'
}
</script>

<template>
  <span
    class="inline-flex items-center gap-1.5 whitespace-nowrap text-xs font-medium"
    :class="plain ? 'text-foreground' : ['rounded-md border px-2 py-0.5', PILL[tone]]"
    :data-tone="tone"
  >
    <span class="size-2 rounded-full shrink-0" :class="DOT[tone]" aria-hidden="true" />
    <span>{{ label }}</span>
  </span>
</template>
