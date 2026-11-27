<script setup lang="ts">
import { ref, watch } from 'vue'
import { authClient } from '~/utils/auth-client'
import { useAuthSession } from '~/composables/useAuthSession'
import RoleBadge from '~/components/dashboard/RoleBadge.vue'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle, CardDescription, CardFooter } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Avatar, AvatarImage, AvatarFallback } from '@/components/ui/avatar'
import {
  CheckIcon,
  AlertCircleIcon,
  RefreshCwIcon,
  CheckCircle2Icon
} from 'lucide-vue-next'
import { asFetchError } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const { user, userRole } = useAuthSession()

const profileName = ref('')
const profileEmail = ref('')
const profileAvatar = ref('')
const profileSuccess = ref('')
const profileError = ref('')
const savingProfile = ref(false)

const currentPassword = ref('')
const newPassword = ref('')
const confirmPassword = ref('')
const passwordSuccess = ref('')
const passwordError = ref('')
const changingPassword = ref(false)

function syncProfileFields() {
  if (user.value) {
    profileName.value = user.value.name || ''
    profileEmail.value = user.value.email || ''
    profileAvatar.value = (user.value as any)?.image || (user.value as any)?.avatar || ''
  }
}

watch(() => user.value, () => {
  syncProfileFields()
}, { immediate: true })

async function handleSaveProfile() {
  savingProfile.value = true
  profileSuccess.value = ''
  profileError.value = ''
  try {
    if (authClient && authClient.updateUser) {
      await authClient.updateUser({
        name: profileName.value,
        image: profileAvatar.value
      })
    }
    if (user.value) {
      Object.assign(user.value, { name: profileName.value, ...(profileAvatar.value ? { image: profileAvatar.value } : {}) })
    }
    profileSuccess.value = t('settings.profile.saved')
  } catch (caught) {
    const err = asFetchError(caught)
    profileError.value = err.message || t('settings.profile.saveFailed')
  } finally {
    savingProfile.value = false
  }
}

async function handleChangePassword() {
  if (!currentPassword.value || !newPassword.value) {
    passwordError.value = t('settings.profile.passwordsRequired')
    return
  }
  if (newPassword.value !== confirmPassword.value) {
    passwordError.value = t('settings.profile.passwordsMismatch')
    return
  }
  if (newPassword.value.length < 8) {
    passwordError.value = t('settings.profile.passwordTooShort')
    return
  }

  changingPassword.value = true
  passwordSuccess.value = ''
  passwordError.value = ''

  try {
    if (authClient && authClient.changePassword) {
      const { error: changeErr } = await authClient.changePassword({
        currentPassword: currentPassword.value,
        newPassword: newPassword.value,
        revokeOtherSessions: true
      })
      if (changeErr) {
        passwordError.value = changeErr.message || t('settings.profile.passwordFailed')
        return
      }
    }
    passwordSuccess.value = t('settings.profile.passwordChanged')
    currentPassword.value = ''
    newPassword.value = ''
    confirmPassword.value = ''
  } catch (caught) {
    const err = asFetchError(caught)
    passwordError.value = err.message || t('settings.profile.passwordFailed')
  } finally {
    changingPassword.value = false
  }
}
</script>

<template>
  <div class="space-y-6">
    <!-- Personal Identity -->
    <Card class="border-border/80">
      <CardHeader>
        <CardTitle class="text-lg">{{ t('settings.profile.title') }}</CardTitle>
        <CardDescription>
          {{ t('settings.profile.description') }}
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-6">
        <div v-if="profileSuccess" class="p-3 rounded-lg bg-emerald-500/15 border border-emerald-500/30 text-emerald-400 text-xs flex items-center gap-2">
          <CheckCircle2Icon class="h-4 w-4 shrink-0" />
          <span>{{ profileSuccess }}</span>
        </div>
        <div v-if="profileError" class="p-3 rounded-lg bg-destructive/15 border border-destructive/30 text-destructive text-xs flex items-center gap-2">
          <AlertCircleIcon class="h-4 w-4 shrink-0" />
          <span>{{ profileError }}</span>
        </div>

        <div class="flex flex-col sm:flex-row items-center gap-6 p-4 rounded-lg bg-muted/30 border border-border/50">
          <Avatar class="h-20 w-20 rounded-lg border-2 border-primary/40">
            <AvatarImage :src="profileAvatar" :alt="profileName" />
            <AvatarFallback class="rounded-lg bg-primary text-primary-foreground font-semibold text-2xl">
              {{ profileName?.charAt(0).toUpperCase() || 'U' }}
            </AvatarFallback>
          </Avatar>
          <div class="space-y-1 text-center sm:text-left">
            <div class="text-lg font-bold">{{ profileName || t('settings.profile.unnamed') }}</div>
            <div class="text-xs text-muted-foreground font-mono">{{ profileEmail }}</div>
            <div class="pt-2 flex flex-wrap gap-2 justify-center sm:justify-start">
              <RoleBadge :role="userRole" />
            </div>
          </div>
        </div>

        <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
          <div class="space-y-1.5">
            <label class="text-xs font-semibold text-muted-foreground">{{ t('settings.profile.fullName') }}</label>
            <Input v-model="profileName" :placeholder="t('settings.profile.fullNamePlaceholder')" />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-semibold text-muted-foreground">{{ t('settings.profile.email') }}</label>
            <Input v-model="profileEmail" :placeholder="'user@heimdall.dev'" :disabled="true" class="bg-muted/50 font-mono text-xs" />
            <p class="text-2xs text-muted-foreground">{{ t('settings.profile.emailHint') }}</p>
          </div>
          <div class="space-y-1.5 md:col-span-2">
            <label class="text-xs font-semibold text-muted-foreground">{{ t('settings.profile.avatar') }}</label>
            <Input v-model="profileAvatar" :placeholder="'https://example.com/avatar.png'" />
          </div>
        </div>
      </CardContent>
      <CardFooter class="flex justify-end gap-2 border-t border-border/50 pt-4">
        <Button size="sm" @click="handleSaveProfile" :disabled="savingProfile">
          <RefreshCwIcon v-if="savingProfile" class="h-3.5 w-3.5 mr-2 animate-spin" />
          <CheckIcon v-else class="h-3.5 w-3.5 mr-2" />
          {{ t('settings.profile.save') }}
        </Button>
      </CardFooter>
    </Card>

    <!-- Password Management -->
    <Card class="border-border/80">
      <CardHeader>
        <CardTitle class="text-lg">{{ t('settings.profile.passwordTitle') }}</CardTitle>
        <CardDescription>
          {{ t('settings.profile.passwordDescription') }}
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div v-if="passwordSuccess" class="p-3 rounded-lg bg-emerald-500/15 border border-emerald-500/30 text-emerald-400 text-xs flex items-center gap-2">
          <CheckCircle2Icon class="h-4 w-4 shrink-0" />
          <span>{{ passwordSuccess }}</span>
        </div>
        <div v-if="passwordError" class="p-3 rounded-lg bg-destructive/15 border border-destructive/30 text-destructive text-xs flex items-center gap-2">
          <AlertCircleIcon class="h-4 w-4 shrink-0" />
          <span>{{ passwordError }}</span>
        </div>

        <div class="space-y-3 max-w-md">
          <div class="space-y-1.5">
            <label class="text-xs font-semibold text-muted-foreground">{{ t('settings.profile.currentPassword') }}</label>
            <Input v-model="currentPassword" type="password" placeholder="••••••••••••" />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-semibold text-muted-foreground">{{ t('settings.profile.newPassword') }}</label>
            <Input v-model="newPassword" type="password" placeholder="••••••••••••" />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-semibold text-muted-foreground">{{ t('settings.profile.confirmPassword') }}</label>
            <Input v-model="confirmPassword" type="password" placeholder="••••••••••••" />
          </div>
        </div>
      </CardContent>
      <CardFooter class="flex justify-end border-t border-border/50 pt-4">
        <Button size="sm" @click="handleChangePassword" :disabled="changingPassword">
          <RefreshCwIcon v-if="changingPassword" class="h-3.5 w-3.5 mr-2 animate-spin" />
          {{ t('settings.profile.changePassword') }}
        </Button>
      </CardFooter>
    </Card>
  </div>
</template>
