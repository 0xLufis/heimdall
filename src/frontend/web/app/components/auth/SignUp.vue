<script setup lang="ts">
/**
 * The sign-up form of an invited person. The address comes from the invitation and cannot be
 * changed (the server refuses any other address for this link); the role and organisation are the
 * invitation's too, so the form only asks for a name, a username and a password.
 *
 * Props
 *  - token       the invitation link token (sent with the sign-up request)
 *  - invitation  what the link is for (address, organisation, role, expiry)
 */
import { Loader2 } from 'lucide-vue-next'
import { authClient } from '~/utils/auth-client'
import { formatDateTime } from '~/utils/dateFormat'
import type { InvitationPreview } from '~/utils/invitations'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
// i18n-allow: jdoe
const { t } = useAppI18n()

const props = defineProps<{ token: string; invitation: InvitationPreview }>()

const name = ref('')
const username = ref('')
const password = ref('')
const isLoading = ref(false)
const error = ref('')

async function onSubmit(event: Event) {
  event.preventDefault()
  if (!password.value || !name.value || !username.value)
    return

  isLoading.value = true
  error.value = ''

  try {
    // `invitationToken` is read by the server's account gate (server/utils/invitationStore.ts).
    const request = {
      email: props.invitation.email,
      password: password.value,
      name: name.value,
      username: username.value,
      invitationToken: props.token,
      callbackURL: '/dashboard'
    }
    const { error: authError } = await authClient.signUp.email(request)

    if (authError) {
      error.value = authError.message || t('auth.signUp.createFailed')
    } else {
      navigateTo('/dashboard')
    }
  } catch {
    error.value = t('auth.signIn.unexpected')
  } finally {
    isLoading.value = false
  }
}
</script>

<template>
  <form class="grid gap-6" data-testid="signup-form" @submit="onSubmit">
    <div class="grid gap-2">
      <Label for="email" class="text-xs font-medium text-muted-foreground">{{ t('auth.signUp.email') }}</Label>
      <Input id="email" :model-value="invitation.email" type="email" readonly aria-describedby="email-hint" class="bg-muted/50 text-muted-foreground" data-testid="signup-email" />
      <p id="email-hint" class="text-xs text-muted-foreground">
        {{ t('auth.signUp.emailHint', { time: formatDateTime(invitation.expiresAt) }) }}
      </p>
    </div>

    <div class="grid grid-cols-2 gap-4">
      <div class="grid gap-2">
        <Label for="name" class="text-xs font-medium text-muted-foreground">{{ t('auth.signUp.name') }}</Label>
        <Input id="name" v-model="name" :placeholder="t('auth.signUp.namePlaceholder')" required autocomplete="name" :disabled="isLoading" />
      </div>
      <div class="grid gap-2">
        <Label for="username" class="text-xs font-medium text-muted-foreground">{{ t('auth.signUp.username') }}</Label>
        <Input id="username" v-model="username" placeholder="jdoe" required autocomplete="username" :disabled="isLoading" />
      </div>
    </div>

    <div class="grid gap-2">
      <Label for="password" class="text-xs font-medium text-muted-foreground">{{ t('auth.signUp.password') }}</Label>
      <PasswordInput id="password" v-model="password" required autocomplete="new-password" :disabled="isLoading" />
    </div>

    <div v-if="error" class="bg-destructive/10 border border-destructive/20 text-destructive text-xs font-medium py-3 px-4 rounded-lg text-center" role="alert" data-testid="signup-error">
      {{ error }}
    </div>

    <Button type="submit" class="w-full font-bold py-6 h-auto" :disabled="isLoading" data-testid="signup-submit">
      <Loader2 v-if="isLoading" class="mr-2 h-4 w-4 animate-spin" />
      {{ isLoading ? t('auth.signUp.creating') : t('auth.signUp.create') }}
    </Button>
  </form>

  <div class="mt-4 text-center text-sm text-muted-foreground">
    {{ t('auth.signUp.alreadyRegistered') }}
    <NuxtLink to="/auth/login" class="underline underline-offset-4 font-bold text-foreground">
      {{ t('auth.signIn.title') }}
    </NuxtLink>
  </div>
</template>
