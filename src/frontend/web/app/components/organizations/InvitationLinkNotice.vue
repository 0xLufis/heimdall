<script setup lang="ts">
/**
 * The one-time sign-up link of an invitation that was just issued. Heimdall sends no e-mail, so the
 * inviter copies the link and hands it over; the server keeps only a hash, so it is shown this once.
 *
 * Props
 *  - email, token, expiresAt  the issued invitation
 * Emits `dismiss`.
 */
import { computed, ref } from 'vue'
import { Check, Copy, X } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { formatDateTime } from '~/utils/dateFormat'
import { invitationLink } from '~/utils/invitations'

const props = defineProps<{ email: string; token: string; expiresAt?: string | null; dismissible?: boolean }>()
defineEmits<{ dismiss: [] }>()

const link = computed(() => invitationLink(props.token, typeof window !== 'undefined' ? window.location.origin : ''))
const copied = ref(false)
const copyFailed = ref(false)
async function copy() {
  try {
    await navigator.clipboard.writeText(link.value)
    copied.value = true
    copyFailed.value = false
    setTimeout(() => { copied.value = false }, 2500)
  } catch {
    // No clipboard access (insecure origin, denied): the field is selectable.
    copyFailed.value = true
  }
}
</script>

<template>
  <div class="rounded-md border border-sky-600/30 bg-sky-500/10 px-3 py-3 text-[13px] text-foreground" role="status" data-testid="invitation-link-notice">
    <div class="flex items-start justify-between gap-3">
      <p class="font-medium">Invitation link for <span class="[overflow-wrap:anywhere]">{{ email }}</span></p>
      <button v-if="dismissible" type="button" class="p-1 -m-1 rounded-md text-muted-foreground hover:text-foreground hover:bg-muted cursor-pointer focus-visible:outline-2 focus-visible:outline-ring" aria-label="Hide the link" @click="$emit('dismiss')"><X class="size-4" /></button>
    </div>
    <p class="mt-1 text-muted-foreground">
      Heimdall does not send e-mail. Copy this link and give it to them yourself. It is shown only now, creates one account for this address<template v-if="expiresAt">, and stops working on {{ formatDateTime(expiresAt) }}</template>.
    </p>
    <div class="mt-2 flex flex-wrap items-center gap-2">
      <Input :model-value="link" readonly class="h-9 flex-1 min-w-0 basis-64 font-mono text-xs bg-background" aria-label="Invitation link" data-testid="invitation-link" @focus="($event.target as HTMLInputElement).select()" />
      <Button type="button" size="sm" variant="outline" class="h-9 gap-1.5" data-testid="invitation-link-copy" @click="copy">
        <component :is="copied ? Check : Copy" class="size-3.5" />{{ copied ? 'Copied' : 'Copy link' }}
      </Button>
    </div>
    <p v-if="copyFailed" class="mt-1 text-xs text-muted-foreground">The browser did not allow copying. Select the link and copy it by hand.</p>
  </div>
</template>
