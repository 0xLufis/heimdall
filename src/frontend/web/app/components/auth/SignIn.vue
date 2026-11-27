<script setup lang="ts">
import { Loader2 } from 'lucide-vue-next'
import { authClient } from '~/utils/auth-client'
import { asFetchError } from '~/utils/fetchError'
import type { AuthSessionState } from '~/composables/useAuthSession'
import { SIGN_IN_RETURN_PARAM, safeReturnPath } from '~/utils/invitations'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
// i18n-allow: SSO, GitHub, Google
const { t } = useAppI18n()

// Where to go after signing in: `?redirect=<path inside the app>` (an invitation an existing account
// accepts), never another origin (safeReturnPath); the dashboard otherwise.
const route = useRoute()
const afterSignIn = computed(() => safeReturnPath(route.query[SIGN_IN_RETURN_PARAM]) ?? '/dashboard')

const email = ref('')
const password = ref('')
const showPassword = ref(false)
const isLoading = ref(false)
const isSsoLoading = ref(false)
const error = ref('')

interface SsoStatus {
  enabled: boolean
  provider: string
  providerName: string
  tenantId: string
  isConfigured: boolean
  allowMockSimulation: boolean
}

const ssoStatus = ref<SsoStatus | null>(null)

onMounted(async () => {
  try {
    const res = await $fetch<SsoStatus>('/api/auth/sso/status')
    ssoStatus.value = res
  } catch {
    // Unknown SSO status: no single sign-on offer (never an invented tenant or the dev simulation).
    ssoStatus.value = null
  }
})

async function onSubmit(event: Event) {
  event.preventDefault()
  if (!email.value || !password.value) {
    return
  }

  isLoading.value = true
  error.value = ''

  try {
    const isEmail = email.value.includes('@')
    const res = isEmail
      ? await authClient.signIn.email({
          email: email.value,
          password: password.value
        })
      : await authClient.signIn.username({
          username: email.value,
          password: password.value
        })

    if (res?.error) {
      error.value = res.error.message || t('auth.signIn.failed')
    } else {
      const authSession = useState<AuthSessionState | null>('auth_user_session', () => null)
      authSession.value = { authenticated: true, user: res?.data?.user }
      await navigateTo(afterSignIn.value)
    }
  } catch (caught) {
    const e = asFetchError(caught)
    // The error can carry request details; log its message only (never the sign-in response or credentials).
    console.error('[SignIn] Sign-in failed:', e?.message || 'unknown error')
    error.value = t('auth.signIn.unexpected')
  } finally {
    isLoading.value = false
  }
}

async function handleAzureSso() {
  isSsoLoading.value = true
  error.value = ''

  try {
    if (ssoStatus.value?.isConfigured) {
      // Live Azure AD credentials configured - trigger Better-Auth OAuth flow
      await authClient.signIn.social({
        provider: 'microsoft',
        callbackURL: afterSignIn.value
      })
    } else if (__HEIMDALL_DEV__ && ssoStatus.value?.allowMockSimulation) {
      // Sandbox / dev environment - use simulated Entra ID claims (dev builds only)
      const res = await $fetch<any>('/api/auth/sso/simulate', {
        method: 'POST',
        body: {
          email: email.value.trim() || undefined
        }
      })

      if (res?.success) {
        const authSession = useState<AuthSessionState | null>('auth_user_session', () => null)
        authSession.value = { authenticated: true, user: res.user }
        await navigateTo(afterSignIn.value)
      } else {
        error.value = t('auth.signIn.entraFailed')
      }
    } else {
      await authClient.signIn.social({
        provider: 'microsoft',
        callbackURL: afterSignIn.value
      })
    }
  } catch (caught) {
    const e = asFetchError(caught)
    console.error('[SignIn] Microsoft SSO error:', caught)
    error.value = e?.message || t('auth.signIn.entraError')
  } finally {
    isSsoLoading.value = false
  }
}

async function handleSocialSignIn(provider: 'github' | 'google') {
  try {
    await authClient.signIn.social({
      provider,
      callbackURL: afterSignIn.value
    })
  } catch (e) {
    error.value = t('auth.signIn.socialFailed', { provider: provider === 'github' ? 'GitHub' : 'Google' })
  }
}
</script>

<template>
  <form class="grid gap-5" @submit.prevent="onSubmit">
    <!-- Primary Enterprise SSO Option: Microsoft Entra ID -->
    <div class="space-y-2">
      <button
        id="btn-azure-sso"
        type="button"
        @click="handleAzureSso"
        :disabled="isSsoLoading || isLoading"
        class="w-full relative group flex items-center justify-between px-4 py-3 rounded-lg border border-border/80 bg-background/95 hover:bg-muted/60 hover:border-primary/50 text-foreground transition-colors duration-200 disabled:opacity-60 disabled:pointer-events-none cursor-pointer"
      >
        <div class="flex items-center gap-3">
          <!-- Microsoft 4-Color Corporate Logo -->
          <svg class="size-5 shrink-0" viewBox="0 0 21 21" fill="none" xmlns="http://www.w3.org/2000/svg">
            <rect x="1" y="1" width="9" height="9" fill="#F25022" />
            <rect x="11" y="1" width="9" height="9" fill="#7FBA00" />
            <rect x="1" y="11" width="9" height="9" fill="#00A4EF" />
            <rect x="11" y="11" width="9" height="9" fill="#FFB900" />
          </svg>
          <div class="text-left">
            <div class="text-xs font-bold tracking-tight">{{ t('auth.signIn.entra') }}</div>
            <div class="text-2xs text-muted-foreground font-mono">
              {{ ssoStatus?.isConfigured ? t('auth.signIn.entraConfigured') : t('auth.signIn.entraSandbox') }}
            </div>
          </div>
        </div>

        <div class="flex items-center gap-1.5">
          <Loader2 v-if="isSsoLoading" class="size-4 animate-spin text-primary" />
          <span
            v-else
            class="text-2xs font-mono font-bold px-2 py-0.5 rounded-full border border-sky-500/30 bg-sky-500/10 text-sky-400"
          >
            SSO
          </span>
        </div>
      </button>

      <!-- Secondary Developer & Social Providers -->
      <div class="grid grid-cols-2 gap-2">
        <Button
          @click="handleSocialSignIn('github')"
          variant="outline"
          type="button"
          size="sm"
          class="w-full text-xs font-medium gap-2 h-9"
        >
          <Icon name="i-lucide-github" class="size-3.5" />
          <span>GitHub</span>
        </Button>
        <Button
          @click="handleSocialSignIn('google')"
          variant="outline"
          type="button"
          size="sm"
          class="w-full text-xs font-medium gap-2 h-9"
        >
          <Icon name="i-lucide-chrome" class="size-3.5" />
          <span>Google</span>
        </Button>
      </div>
    </div>

    <!-- Visual Divider -->
    <div class="relative my-1">
      <div class="absolute inset-0 flex items-center">
        <span class="w-full border-t border-border/70" />
      </div>
      <div class="relative flex justify-center text-xs">
        <span class="bg-card px-2.5 text-muted-foreground font-mono text-2xs font-semibold">
          {{ t('auth.signIn.orToken') }}
        </span>
      </div>
    </div>

    <div class="grid gap-2">
      <Label for="email" class="text-xs font-medium text-muted-foreground">
        {{ t('auth.signIn.identifier') }}
      </Label>
      <Input
        id="email"
        v-model="email"
        type="text"
        :placeholder="t('auth.signIn.identifierPlaceholder')"
        :disabled="isLoading"
        auto-capitalize="none"
        auto-complete="email"
        auto-correct="off"
        required
      />
    </div>
    <div class="grid gap-2">
      <div class="flex items-center">
        <Label for="password" class="text-xs font-medium text-muted-foreground">
          {{ t('auth.signIn.password') }}
        </Label>
        <NuxtLink
          to="/auth/forgot-password"
          class="ml-auto inline-block text-xs underline underline-offset-4 opacity-70 hover:opacity-100"
        >
          {{ t('auth.signIn.recovery') }}
        </NuxtLink>
      </div>
      <div class="relative">
        <Input
          id="password"
          v-model="password"
          :type="showPassword ? 'text' : 'password'"
          class="pr-10"
          :placeholder="t('auth.signIn.passwordPlaceholder')"
          required
        />
        <Button
          type="button"
          variant="ghost"
          size="icon"
          class="absolute right-0 top-0 h-full px-2 py-2 hover:bg-transparent"
          @click="showPassword = !showPassword"
        >
          <Icon
            v-if="showPassword"
            name="i-lucide-eye"
            class="size-4"
            aria-hidden="true"
          />
          <Icon v-else name="i-lucide-eye-off" class="size-4" aria-hidden="true" />
          <span class="sr-only">
            {{ showPassword ? t('auth.signIn.hidePassword') : t('auth.signIn.showPassword') }}
          </span>
        </Button>
      </div>
    </div>

    <div v-if="error" class="bg-destructive/10 border border-destructive/20 text-destructive text-2xs font-bold py-3 px-4 rounded-lg text-center">
      {{ error }}
    </div>

    <button
      id="btn-login-submit"
      type="submit"
      @click="onSubmit"
      class="w-full font-bold py-3 px-4 rounded-lg bg-primary text-primary-foreground hover:bg-primary/90 transition-colors flex items-center justify-center gap-2 cursor-pointer disabled:opacity-50 disabled:pointer-events-none"
      :disabled="isLoading"
    >
      <Loader2 v-if="isLoading" class="mr-2 h-4 w-4 animate-spin" />
      {{ isLoading ? t('auth.signIn.submitting') : t('auth.signIn.submit') }}
    </button>
  </form>
  <div class="mt-4 text-center text-sm text-muted-foreground">
    {{ t('auth.signIn.noAccount') }}
    <NuxtLink to="/auth/signup" class="underline underline-offset-4 font-bold text-foreground">
      {{ t('auth.signIn.byInvitation') }}
    </NuxtLink>
  </div>
</template>
