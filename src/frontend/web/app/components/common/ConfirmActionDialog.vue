<script setup lang="ts">
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'

/**
 * Confirmation for destructive actions (delete, revoke). Replaces `window.confirm`, which cannot
 * be styled, blocks the page and is suppressed by some kiosk browsers.
 */
const props = withDefaults(defineProps<{
  open: boolean
  title: string
  description?: string
  confirmLabel?: string
  /** Disables the buttons while the action runs. */
  busy?: boolean
}>(), {
  description: '',
  confirmLabel: 'Delete',
  busy: false
})

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void
  (e: 'confirm'): void
}>()
</script>

<template>
  <Dialog :open="props.open" @update:open="emit('update:open', $event)">
    <DialogContent class="sm:max-w-md" role="alertdialog">
      <DialogHeader>
        <DialogTitle>{{ props.title }}</DialogTitle>
        <DialogDescription v-if="props.description">{{ props.description }}</DialogDescription>
      </DialogHeader>
      <slot />
      <DialogFooter class="gap-2">
        <Button variant="outline" size="sm" :disabled="props.busy" @click="emit('update:open', false)">Cancel</Button>
        <Button variant="destructive" size="sm" :disabled="props.busy" data-testid="confirm-action" @click="emit('confirm')">
          {{ props.confirmLabel }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
