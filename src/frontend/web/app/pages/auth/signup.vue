<script setup lang="ts">
/**
 * Creating an account: /auth/signup?invitation=<token>.
 * Accounts are by invitation only. Without a token (or with one that is unknown, used, withdrawn or
 * expired) the page says so and offers sign-in; with a valid one it shows whom the invitation is
 * for (address, organisation, role) and the form to set a name, a username and a password.
 * The server enforces all of it (server/utils/invitationRules.ts); this page only explains.
 *
 * Data: `GET /api/invitations/<token>` (public; the token is the credential).
 */
import { computed, onMounted, ref } from 'vue'
import { useRoute } from 'vue-router'
import { asFetchError } from '~/utils/fetchError'
import { INVITATION_QUERY_PARAM, type InvitationPreview } from '~/utils/invitations'

definePageMeta({
  layout: false,
})

const route = useRoute()
const token = computed(() => {
  const raw = route.query[INVITATION_QUERY_PARAM]
  return String(Array.isArray(raw) ? raw[0] ?? '' : raw ?? '').trim()
})

type State = 'checking' | 'none' | 'invalid' | 'valid'
const state = ref<State>(token.value ? 'checking' : 'none')
const invitation = ref<InvitationPreview | null>(null)
const refusal = ref('')

async function check() {
  if (!token.value) { state.value = 'none'; return }
  state.value = 'checking'
  try {
    invitation.value = await $fetch<InvitationPreview>(`/api/invitations/${encodeURIComponent(token.value)}`)
    state.value = 'valid'
  } catch (caught) {
    const e = asFetchError(caught)
    const status = e?.statusCode ?? e?.response?.status
    refusal.value = status === 404 || status === 410
      ? (e?.data?.statusMessage || e?.statusMessage || 'This invitation link is not valid.')
      : 'The invitation could not be checked. Try again in a moment.'
    state.value = 'invalid'
  }
}
onMounted(check)
</script>

<template>
  <LayoutAuth>
    <div class="grid mx-auto max-w-sm gap-6" data-testid="signup-page" :data-state="state">
      <div class="grid gap-2 text-center">
        <h1 class="text-3xl font-bold tracking-tight">
          {{ state === 'valid' ? 'Create your account' : 'Accounts are by invitation' }}
        </h1>
        <p v-if="state === 'checking'" class="text-sm text-muted-foreground" role="status">Checking the invitation…</p>
        <p v-else-if="state === 'valid' && invitation" class="text-balance text-sm text-muted-foreground" data-testid="signup-invitation-summary">
          You were invited to join <span class="font-medium text-foreground">{{ invitation.organizationName || 'an organisation' }}</span> as {{ invitation.userRoleLabel }}.
        </p>
        <p v-else-if="state === 'invalid'" class="text-balance text-sm text-muted-foreground" role="alert" data-testid="signup-invitation-refusal">{{ refusal }}</p>
        <p v-else class="text-balance text-sm text-muted-foreground" data-testid="signup-no-invitation">
          Heimdall has no open registration. A manager of your organisation or a platform administrator invites you with a personal link; open that link to create your account.
        </p>
      </div>

      <AuthSignUp v-if="state === 'valid' && invitation" :token="token" :invitation="invitation" />
      <template v-else-if="state !== 'checking'">
        <p v-if="state === 'invalid'" class="text-center text-sm text-muted-foreground">
          Ask whoever invited you for a new link. If you already created your account, sign in.
        </p>
        <NuxtLink to="/auth/login" class="inline-flex items-center justify-center h-11 px-4 rounded-lg bg-primary text-primary-foreground text-sm font-bold hover:bg-primary/90" data-testid="signup-to-login">
          Sign in
        </NuxtLink>
      </template>
    </div>
  </LayoutAuth>
</template>
