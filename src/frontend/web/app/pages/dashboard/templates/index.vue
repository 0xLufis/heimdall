<script setup lang="ts">
import { computed, ref } from 'vue'
import { useElementBounding } from '@vueuse/core'
import TemplateVisualEditor from '~/components/templates/TemplateVisualEditor.vue'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// The studio fills the viewport below the layout's header and scrolls inside its panels, never the page: its height
// is what is left under its own top edge (the header's height differs between breakpoints).
const studio = ref<HTMLElement | null>(null)
const { top } = useElementBounding(studio)
const studioHeight = computed(() => `calc(100dvh - ${Math.max(0, Math.round(top.value))}px)`)
</script>

<template>
  <!-- The negative margins cancel the layout's page padding (p-4, lg:p-6). -->
  <div ref="studio" class="-m-4 lg:-m-6 overflow-hidden" :style="{ height: studioHeight }" data-testid="template-studio">
    <TemplateVisualEditor />
  </div>
</template>
