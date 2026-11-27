<script setup lang="ts">
/**
 * One connectivity banner for the dashboard (UI review r10): offline (with the time the data is from), a page that
 * cannot open offline, an interrupted live connection, and "Reconnected – refreshed" once the browser is back. The
 * wording is `connectivityBanner` (utils/connectivity.ts); the state is `useConnectivity`.
 */
import { computed, onMounted } from 'vue'
import { RefreshCw, WifiOff, Wifi, Radio } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { connectivityBanner } from '~/utils/connectivity'
import { listenToConnectivity, useConnectivity } from '~/composables/useConnectivity'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const state = useConnectivity()
onMounted(() => listenToConnectivity())

const banner = computed(() => connectivityBanner({
  online: state.online.value,
  live: state.live.value,
  offlineSince: state.offlineSince.value,
  reconnectedAt: state.reconnectedAt.value,
  refreshed: state.refreshed.value,
  unavailablePath: state.unavailablePath.value,
  liveWasConnected: state.liveWasConnected.value
}))

const TONES = {
  offline: 'bg-slate-800 text-slate-50 dark:bg-slate-200 dark:text-slate-900',
  warning: 'bg-amber-100 text-amber-950 border-b border-amber-300 dark:bg-amber-950 dark:text-amber-100 dark:border-amber-800',
  ok: 'bg-emerald-100 text-emerald-950 border-b border-emerald-300 dark:bg-emerald-950 dark:text-emerald-100 dark:border-emerald-800'
} as const
const ICONS = { offline: WifiOff, warning: Radio, ok: Wifi } as const

function reload() {
  if (typeof window !== 'undefined') window.location.reload()
}
</script>

<template>
  <div
    v-if="banner"
    role="status"
    aria-live="polite"
    class="sticky top-0 z-40 flex flex-wrap items-center gap-x-3 gap-y-1 px-4 py-2 text-xs font-medium"
    :class="TONES[banner.tone]"
    data-testid="connectivity-banner"
    :data-tone="banner.tone"
  >
    <component :is="ICONS[banner.tone]" class="size-4 shrink-0" aria-hidden="true" />
    <span class="min-w-0 flex-1">{{ banner.text }}</span>
    <Button v-if="banner.offerReload" size="sm" variant="outline" class="h-7 text-xs gap-1.5 bg-transparent" data-testid="connectivity-reload" @click="reload">
      <RefreshCw class="size-3.5" aria-hidden="true" /> {{ t('auth.connectivity.reload') }}
    </Button>
  </div>
</template>
