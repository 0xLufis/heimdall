<script setup lang="ts">
/**
 * One-line notice above content the signed-in user may read but not change: why the edit controls
 * are locked or hidden. The controls themselves use `RbacButton` (locked, with the same reason as a
 * tooltip) or are left out. For a page the user may not open at all use `PageState kind="forbidden"`.
 *
 * Props
 *  - message  the reason, naming who may edit (e.g. an `RBAC_TOOLTIPS` entry)
 */
import { Lock } from 'lucide-vue-next'

defineProps<{ message: string }>()
</script>

<template>
  <div class="flex items-start gap-2 rounded-lg border border-border bg-muted/40 px-3 py-2 text-xs text-muted-foreground" role="note" data-testid="read-only-notice">
    <Lock class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
    <span><span class="font-medium text-foreground">Read only.</span> {{ message }}</span>
  </div>
</template>
