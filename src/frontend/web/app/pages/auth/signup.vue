<script setup lang="ts">
/**
 * Creating an account: /auth/signup?invitation=<token>.
 * Accounts are by invitation only. Without a token (or with one that is unknown, used, withdrawn or
 * expired) the page says so and offers sign-in; with a valid one it shows whom the invitation is
 * for (address, organisation, role) and the form to set a name, a username and a password.
 * The server enforces all of it (server/utils/invitationRules.ts); this page only explains.
 *
 * An invitation for an address that already has an account (`accountExists`) creates nothing: its
 * holder signs in (the sign-in page returns here) and joins the organisation with one button. The
 * account keeps its role. Signed in as another account, the page says so.
 *
 * Data: `GET /api/invitations/<token>` (public; the token is the credential),
 * `POST /api/invitations/<token>/accept` (signed in as the invited address).
 */
import { computed, onMounted, ref } from 'vue'
import { useRoute } from 'vue-router'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { INVITATION_QUERY_PARAM, invitationPath, signInReturningTo, type AcceptedInvitation, type InvitationPreview } from '~/utils/invitations'
import type { AuthSessionState } from '~/composables/useAuthSession'
import { useAppI18n } from '~/composables/useAppI18n'
import { localizedRoleLabel } from '~/utils/roleDisplay'

definePageMeta({
  layout: false
})

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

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
      ? (e?.data?.statusMessage || e?.statusMessage || t('auth.signUp.invalidLink'))
      : t('auth.signUp.checkFailed')
    state.value = 'invalid'
  }
}
onMounted(check)

// An existing account accepts instead of signing up.
const authSession = useState<AuthSessionState | null>('auth_user_session', () => null)
const signedInEmail = computed(() => (authSession.value?.authenticated ? String(authSession.value.user?.email ?? '') : ''))
const joinsWithAccount = computed(() => state.value === 'valid' && invitation.value?.accountExists === true)
const signedInAsInvitee = computed(() => !!signedInEmail.value && signedInEmail.value.trim().toLowerCase() === invitation.value?.email.trim().toLowerCase())
const signInLink = computed(() => signInReturningTo(invitationPath(token.value)))
const joining = ref(false)
const joinError = ref('')

async function join() {
  joining.value = true
  joinError.value = ''
  try {
    await $fetch<AcceptedInvitation>(`/api/invitations/${encodeURIComponent(token.value)}/accept`, { method: 'POST' })
    await navigateTo('/dashboard')
  } catch (caught) {
    joinError.value = fetchErrorMessage(caught, t('auth.signUp.acceptFailed'))
  } finally {
    joining.value = false
  }
}
</script>

<template>
  <LayoutAuth>
    <div class="grid mx-auto max-w-sm gap-6" data-testid="signup-page" :data-state="state">
      <div class="grid gap-2 text-center">
        <h1 class="text-3xl font-bold tracking-tight">
          {{ joinsWithAccount ? t('auth.signUp.titleJoin') : state === 'valid' ? t('auth.signUp.titleCreate') : t('auth.signUp.titleInvitationOnly') }}
        </h1>
        <p v-if="state === 'checking'" class="text-sm text-muted-foreground" role="status">{{ t('auth.signUp.checking') }}</p>
        <p v-else-if="joinsWithAccount && invitation" class="text-balance text-sm text-muted-foreground" data-testid="signup-invitation-summary">
          {{ t('auth.signUp.existingAccount', { email: invitation.email, organisation: invitation.organizationName || t('auth.signUp.anOrganisation') }) }}
        </p>
        <p v-else-if="state === 'valid' && invitation" class="text-balance text-sm text-muted-foreground" data-testid="signup-invitation-summary">
          {{ t('auth.signUp.invited', { organisation: invitation.organizationName || t('auth.signUp.anOrganisation'), role: localizedRoleLabel(invitation.userRole) }) }}
        </p>
        <p v-else-if="state === 'invalid'" class="text-balance text-sm text-muted-foreground" role="alert" data-testid="signup-invitation-refusal">{{ refusal }}</p>
        <p v-else class="text-balance text-sm text-muted-foreground" data-testid="signup-no-invitation">
          {{ t('auth.signUp.noInvitation') }}
        </p>
      </div>

      <div v-if="joinsWithAccount && invitation" class="grid gap-3" data-testid="signup-join">
        <template v-if="signedInAsInvitee">
          <button
            type="button"
            class="inline-flex items-center justify-center h-11 px-4 rounded-lg bg-primary text-primary-foreground text-sm font-bold hover:bg-primary/90 disabled:opacity-60"
            :disabled="joining"
            data-testid="signup-join-button"
            @click="join"
          >
            {{ joining ? t('auth.signUp.joining') : t('auth.signUp.join', { organisation: invitation.organizationName || t('auth.signUp.theOrganisation') }) }}
          </button>
          <p v-if="joinError" class="text-center text-sm text-destructive" role="alert" data-testid="signup-join-error">{{ joinError }}</p>
        </template>
        <template v-else>
          <p v-if="signedInEmail" class="text-center text-sm text-muted-foreground" role="alert" data-testid="signup-join-other-account">
            {{ t('auth.signUp.otherAccount', { current: signedInEmail, email: invitation.email }) }}
          </p>
          <NuxtLink v-else :to="signInLink" class="inline-flex items-center justify-center h-11 px-4 rounded-lg bg-primary text-primary-foreground text-sm font-bold hover:bg-primary/90" data-testid="signup-join-sign-in">
            {{ t('auth.signUp.signInToAccept') }}
          </NuxtLink>
        </template>
      </div>
      <AuthSignUp v-else-if="state === 'valid' && invitation" :token="token" :invitation="invitation" />
      <template v-else-if="state !== 'checking'">
        <p v-if="state === 'invalid'" class="text-center text-sm text-muted-foreground">
          {{ t('auth.signUp.askForNewLink') }}
        </p>
        <NuxtLink to="/auth/login" class="inline-flex items-center justify-center h-11 px-4 rounded-lg bg-primary text-primary-foreground text-sm font-bold hover:bg-primary/90" data-testid="signup-to-login">
          {{ t('auth.signIn.title') }}
        </NuxtLink>
      </template>
    </div>
  </LayoutAuth>
</template>
