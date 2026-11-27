<script setup lang="ts">
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

/**
 * Confirmation for destructive actions (delete, revoke) and for consequential changes that are not destructive
 * (a role change, a hand-over: `confirmVariant="default"`, so red stays reserved for deletes). Replaces
 * `window.confirm`, which cannot be styled, blocks the page and is suppressed by some kiosk browsers.
 */
const props = withDefaults(defineProps<{
  open: boolean
  title: string
  description?: string
  confirmLabel?: string
  /** Disables the buttons while the action runs. */
  busy?: boolean
  /** The confirm button's style: red for deletes and revocations, the primary style for other changes. */
  confirmVariant?: 'destructive' | 'default'
}>(), {
  description: '',
  confirmLabel: '',
  busy: false,
  confirmVariant: 'destructive'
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
        <Button variant="outline" size="sm" :disabled="props.busy" @click="emit('update:open', false)">{{ t('common.actions.cancel') }}</Button>
        <Button :variant="props.confirmVariant" size="sm" :disabled="props.busy" data-testid="confirm-action" @click="emit('confirm')">
          {{ props.confirmLabel || t('common.actions.delete') }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
