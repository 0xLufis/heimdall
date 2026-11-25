<script setup lang="ts">
/** One panel of a `ResizablePanelGroup`; sizes are percentages of the group. Its content scrolls inside it. */
import type { SplitterPanelEmits, SplitterPanelProps } from 'reka-ui'
import type { HTMLAttributes } from 'vue'
import { reactiveOmit } from '@vueuse/core'
import { SplitterPanel, useForwardPropsEmits } from 'reka-ui'
import { cn } from '~/lib/utils'

const props = defineProps<SplitterPanelProps & { class?: HTMLAttributes['class'] }>()
const emits = defineEmits<SplitterPanelEmits>()

const delegatedProps = reactiveOmit(props, 'class')
const forwarded = useForwardPropsEmits(delegatedProps, emits)
</script>

<template>
  <!-- min-w-0 / min-h-0: the panel may be smaller than its content, which then scrolls instead of pushing the handle. -->
  <SplitterPanel data-slot="resizable-panel" v-bind="forwarded" :class="cn('min-w-0 min-h-0', props.class)">
    <slot />
  </SplitterPanel>
</template>
