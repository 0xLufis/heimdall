<script lang="ts" setup>
import type { ToasterProps } from 'vue-sonner'
import { computed } from 'vue'
import { Toaster as Sonner } from 'vue-sonner'
// The toaster is positioned and styled by this sheet only; without it toasts render unstyled at the end of the page,
// behind the sidebar, and no validation error, refusal or success message is ever seen.
import 'vue-sonner/style.css'

const props = defineProps<ToasterProps>()

// vue-sonner defaults to the light theme: in dark mode that was a white toast on the dark UI. Follow the app's colour
// mode (the resolved value, never "system") unless a caller sets a theme explicitly.
const colorMode = useColorMode()
const theme = computed<ToasterProps['theme']>(() => props.theme ?? (colorMode.value === 'light' ? 'light' : 'dark'))
</script>

<template>
  <Sonner
    class="toaster group"
    v-bind="props"
    :theme="theme"
    :style="{
      '--normal-bg': 'var(--popover)',
      '--normal-text': 'var(--popover-foreground)',
      '--normal-border': 'var(--border)'

    }"
  />
</template>
