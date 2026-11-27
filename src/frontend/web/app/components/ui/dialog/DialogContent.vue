<script setup lang="ts">
import { useAppI18n } from '~/composables/useAppI18n'
import type { DialogContentEmits, DialogContentProps } from 'reka-ui'
import type { HTMLAttributes } from 'vue'
import { reactiveOmit } from '@vueuse/core'
import { X } from 'lucide-vue-next'
import {
  DialogClose,
  DialogContent,

  DialogPortal,
  useForwardPropsEmits
} from 'reka-ui'
import { cn } from '~/lib/utils'
import DialogOverlay from './DialogOverlay.vue'

const { t } = useAppI18n()

interface Props extends DialogContentProps {
  class?: HTMLAttributes['class']
  showClose?: boolean
  hideClose?: boolean
}

// The root is a teleport, which cannot carry attributes: `data-testid`, `role`, `aria-*` and listeners
// given to the dialog go to its content element instead (they were dropped with a Vue warning).
defineOptions({ inheritAttrs: false })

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
    <DialogOverlay />
    <DialogContent
      data-slot="dialog-content"
      v-bind="{ ...$attrs, ...forwarded }"
      :class="
        cn(
          'bg-background data-[state=open]:animate-in data-[state=closed]:animate-out data-[state=closed]:fade-out-0 data-[state=open]:fade-in-0 data-[state=closed]:zoom-out-95 data-[state=open]:zoom-in-95 fixed top-[50%] left-[50%] z-50 grid w-full max-w-[calc(100%-2rem)] translate-x-[-50%] translate-y-[-50%] gap-4 rounded-lg border p-6 shadow-lg duration-200 sm:max-w-lg',
          props.class
        )"
    >
      <slot />

      <DialogClose
        v-if="showClose && !hideClose"
        data-slot="dialog-close"
        class="ring-offset-background focus:ring-ring data-[state=open]:bg-accent data-[state=open]:text-muted-foreground absolute top-4 right-4 rounded-lg p-1 opacity-70 transition-opacity hover:opacity-100 hover:bg-muted focus:ring-2 focus:ring-offset-2 focus:outline-hidden disabled:pointer-events-none [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4 cursor-pointer z-50"
      >
        <X />
        <span class="sr-only">{{ t('common.actions.close') }}</span>
      </DialogClose>
    </DialogContent>
  </DialogPortal>
</template>
