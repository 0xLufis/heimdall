<script setup lang="ts">
import { computed } from 'vue'
import type { LauncherResult } from '~/types/launcher'
import { generateQrDataUrl } from '~/utils/qrSvgRenderer'

/**
 * Preview pane of the launcher (wide screens): the selected result's summary, rendered from the
 * result itself (station state, ticket summary, controller health, part stock), or a QR code
 * after "Show QR code".
 */
const props = defineProps<{
  result: LauncherResult | null
  qr: { text: string; title: string } | null
}>()

const qrUrl = computed(() => (props.qr ? generateQrDataUrl(props.qr.text) : ''))

const TONE: Record<string, string> = {
  ok: 'text-emerald-700 dark:text-emerald-400',
  warn: 'text-amber-700 dark:text-amber-400',
  bad: 'text-rose-700 dark:text-rose-400',
  muted: 'text-muted-foreground'
}
</script>

<template>
  <aside class="flex h-full flex-col gap-3 overflow-y-auto p-4 text-sm" aria-label="Preview" data-testid="launcher-preview">
    <template v-if="qr">
      <h3 class="font-semibold">{{ qr.title }}</h3>
      <img :src="qrUrl" :alt="`QR code: ${qr.text}`" class="mx-auto w-48 h-48 rounded bg-white p-2" />
      <p class="break-all text-xs text-muted-foreground">{{ qr.text }}</p>
      <p class="text-xs text-muted-foreground">Esc to go back.</p>
    </template>
    <template v-else-if="result?.preview">
      <div class="flex items-start gap-2">
        <Icon :name="result.icon" class="mt-0.5 size-5 shrink-0 text-muted-foreground" aria-hidden="true" />
        <div class="min-w-0">
          <h3 class="font-semibold break-words">{{ result.preview.title }}</h3>
          <p v-if="result.preview.subtitle" class="text-xs text-muted-foreground break-words">{{ result.preview.subtitle }}</p>
        </div>
      </div>
      <p v-if="result.preview.description" class="text-xs text-muted-foreground">{{ result.preview.description }}</p>
      <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1.5 text-xs">
        <template v-for="f in result.preview.fields" :key="f.label">
          <dt class="text-muted-foreground">{{ f.label }}</dt>
          <dd class="min-w-0 break-words font-medium" :class="f.tone ? TONE[f.tone] : ''">{{ f.value }}</dd>
        </template>
      </dl>
    </template>
    <template v-else-if="result">
      <div class="flex items-start gap-2">
        <Icon :name="result.icon" class="mt-0.5 size-5 shrink-0 text-muted-foreground" aria-hidden="true" />
        <div class="min-w-0">
          <h3 class="font-semibold break-words">{{ result.title }}</h3>
          <p v-if="result.subtitle" class="text-xs text-muted-foreground break-words">{{ result.subtitle }}</p>
        </div>
      </div>
      <p v-if="result.actions[0]" class="text-xs text-muted-foreground">Enter: {{ result.actions[0].label }}</p>
    </template>
    <p v-else class="m-auto text-xs text-muted-foreground">Nothing selected.</p>
  </aside>
</template>
