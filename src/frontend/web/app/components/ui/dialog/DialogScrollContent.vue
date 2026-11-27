<script setup lang="ts">
import { useAppI18n } from '~/composables/useAppI18n'
import type { DialogContentEmits, DialogContentProps } from 'reka-ui'
import type { HTMLAttributes } from 'vue'
import { reactiveOmit } from '@vueuse/core'
import { X } from 'lucide-vue-next'
import {
  DialogClose,
  DialogContent,

  DialogOverlay,
  DialogPortal,
  useForwardPropsEmits
} from 'reka-ui'
import { cn } from '~/lib/utils'

const { t } = useAppI18n()

interface Props extends DialogContentProps {
  class?: HTMLAttributes['class']
  showClose?: boolean
  hideClose?: boolean
}

const props = withDefaults(defineProps<Props>(), {
  showClose: true,
  hideClose: false
})
const emits = defineEmits<DialogContentEmits>()

const delegatedProps = reactiveOmit(props, 'class', 'showClose', 'hideClose')

const forwarded = useForwardPropsEmits(delegatedProps, emits)
</script>

<template>
  <DialogPortal>
    <DialogOverlay
      class="fixed inset-0 z-40 grid place-items-center overflow-y-auto bg-background/20 backdrop-blur-none data-[state=open]:animate-in data-[state=closed]:animate-out data-[state=closed]:fade-out-0 data-[state=open]:fade-in-0"
    >
      <DialogContent
        :class="
          cn(
            'relative z-50 grid w-full max-w-lg my-8 gap-4 border border-border bg-background p-6 shadow-lg duration-200 sm:rounded-lg md:w-full',
            props.class
          )
        "
        v-bind="forwarded"
        @pointer-down-outside="(event) => {
          const originalEvent = event.detail.originalEvent;
          const target = originalEvent.target as HTMLElement;
          if (originalEvent.offsetX > target.clientWidth || originalEvent.offsetY > target.clientHeight) {
            event.preventDefault();
          }
        }"
      >
        <slot />

        <DialogClose
          v-if="showClose && !hideClose"
          data-slot="dialog-close"
          class="absolute top-4 right-4 p-1 transition-colors rounded-lg hover:bg-muted text-muted-foreground hover:text-foreground cursor-pointer z-50"
        >
          <X class="w-4 h-4" />
          <span class="sr-only">{{ t('common.actions.close') }}</span>
        </DialogClose>
      </DialogContent>
    </DialogOverlay>
  </DialogPortal>
</template>
