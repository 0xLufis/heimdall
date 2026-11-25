<script setup lang="ts">
/**
 * The draggable divider between two panels: a 1px line with a wider invisible hit area, a grip when `withHandle`
 * is set. Keyboard: focus it and use the arrow keys (Home / End for the limits).
 */
import type { SplitterResizeHandleEmits, SplitterResizeHandleProps } from 'reka-ui'
import type { HTMLAttributes } from 'vue'
import { reactiveOmit } from '@vueuse/core'
import { GripVertical } from 'lucide-vue-next'
import { SplitterResizeHandle, useForwardPropsEmits } from 'reka-ui'
import { cn } from '~/lib/utils'

const props = defineProps<SplitterResizeHandleProps & { class?: HTMLAttributes['class'], withHandle?: boolean }>()
const emits = defineEmits<SplitterResizeHandleEmits>()

const delegatedProps = reactiveOmit(props, 'class', 'withHandle')
const forwarded = useForwardPropsEmits(delegatedProps, emits)
</script>

<template>
  <SplitterResizeHandle
    data-slot="resizable-handle"
    v-bind="forwarded"
    :class="cn(
      'bg-border relative flex shrink-0 items-center justify-center outline-none transition-colors',
      'hover:bg-primary/50 data-[state=drag]:bg-primary focus-visible:bg-primary',
      'data-[orientation=horizontal]:w-px data-[orientation=horizontal]:cursor-col-resize',
      'data-[orientation=vertical]:h-px data-[orientation=vertical]:cursor-row-resize',
      'after:absolute after:content-[\'\']',
      'data-[orientation=horizontal]:after:inset-y-0 data-[orientation=horizontal]:after:-inset-x-1.5',
      'data-[orientation=vertical]:after:inset-x-0 data-[orientation=vertical]:after:-inset-y-1.5',
      props.class
    )"
  >
    <div
      v-if="props.withHandle"
      class="bg-border text-muted-foreground z-10 flex h-5 w-3 items-center justify-center rounded-sm border"
      :class="'[[data-orientation=vertical]>&]:rotate-90'"
    >
      <GripVertical class="size-2.5" aria-hidden="true" />
    </div>
  </SplitterResizeHandle>
</template>
