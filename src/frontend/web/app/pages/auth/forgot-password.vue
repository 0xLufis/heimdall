<script setup lang="ts">
import { ref } from 'vue'
import { KeyRound, ArrowLeft, Mail, ShieldAlert, CheckCircle } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { Label } from '~/components/ui/label'
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({
  layout: false
})

// i18n: every user-visible text goes through t()
// i18n-allow: operator, factory, domain, XXXX-XXXX-XXXX-XXXX
const { t } = useAppI18n()

const emailOrUsername = ref('')
const recoveryKey = ref('')
const isSubmitted = ref(false)
const isLoading = ref(false)
const activeTab = ref<'email' | 'key'>('email')

async function handleReset(e: Event) {
  e.preventDefault()
  if (!emailOrUsername.value && !recoveryKey.value) return

  isLoading.value = true
  // Simulate dispatch of token reset
  setTimeout(() => {
    isLoading.value = false
    isSubmitted.value = true
  }, 600)
}
</script>

<template>
  <div class="min-h-screen bg-background flex flex-col justify-center items-center p-6 selection:bg-primary selection:text-primary-foreground">
    <div class="w-full max-w-md bg-card border border-border rounded-lg overflow-hidden p-8">

      <div class="flex items-center justify-between gap-2 mb-6">
        <NuxtLink to="/auth/login" class="inline-flex items-center gap-2 text-xs font-semibold text-muted-foreground hover:text-foreground transition-colors">
          <ArrowLeft class="w-4 h-4" />
          {{ t('auth.forgot.back') }}
        </NuxtLink>
        <LanguageSwitcher />
      </div>

      <div class="flex items-center gap-3 mb-6">
        <KeyRound class="w-6 h-6 shrink-0 text-muted-foreground" />
        <div>
          <h1 class="text-2xl font-semibold tracking-tight text-foreground">
            {{ t('auth.forgot.title') }}
          </h1>
          <p class="text-xs text-muted-foreground mt-0.5">
            {{ t('auth.forgot.subtitle') }}
          </p>
        </div>
      </div>

      <div v-if="isSubmitted" class="p-6 bg-emerald-500/10 border border-emerald-500/30 rounded-lg text-center space-y-3 animate-in fade-in zoom-in-95 duration-200">
        <CheckCircle class="w-6 h-6 shrink-0 text-emerald-600 dark:text-emerald-400" />
        <h3 class="text-sm font-semibold tracking-tight text-emerald-700 dark:text-emerald-300">
          {{ t('auth.forgot.sentTitle') }}
        </h3>
        <p class="text-xs text-muted-foreground">
          {{ t('auth.forgot.sentText') }}
        </p>
        <Button @click="isSubmitted = false" variant="outline" class="w-full mt-4 text-xs font-bold border-emerald-500/30 text-emerald-700 dark:text-emerald-300 hover:bg-emerald-500/10">
          {{ t('auth.forgot.again') }}
        </Button>
      </div>

      <form v-else @submit="handleReset" class="space-y-6">
        <div class="p-1 bg-muted rounded-lg border border-border flex gap-1">
          <Button
            type="button"
            variant="ghost"
            size="sm"
            @click="activeTab = 'email'"
            :class="activeTab === 'email' ? 'bg-card text-foreground border border-border' : 'text-muted-foreground hover:text-foreground'"
            class="flex-1 rounded-lg text-2xs font-semibold"
          >
            <Mail class="w-3.5 h-3.5 mr-1.5" />
            {{ t('auth.forgot.emailTab') }}
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="sm"
            @click="activeTab = 'key'"
            :class="activeTab === 'key' ? 'bg-card text-foreground border border-border' : 'text-muted-foreground hover:text-foreground'"
            class="flex-1 rounded-lg text-2xs font-semibold"
          >
            <ShieldAlert class="w-3.5 h-3.5 mr-1.5" />
            {{ t('auth.forgot.keyTab') }}
          </Button>
        </div>

        <div v-if="activeTab === 'email'" class="space-y-2">
          <Label class="text-xs font-medium text-muted-foreground">
            {{ t('auth.forgot.emailLabel') }}
          </Label>
          <Input
            v-model="emailOrUsername"
            type="text"
            placeholder="operator@factory.domain"
            required
            class="bg-background border-border rounded-lg h-11 text-foreground placeholder:text-muted-foreground"
          />
        </div>

        <div v-else class="space-y-2">
          <Label class="text-xs font-medium text-muted-foreground">
            {{ t('auth.forgot.keyLabel') }}
          </Label>
          <Input
            v-model="recoveryKey"
            type="password"
            placeholder="XXXX-XXXX-XXXX-XXXX"
            required
            class="bg-background border-border rounded-lg h-11 text-foreground font-mono placeholder:text-muted-foreground"
          />
        </div>

        <Button
          type="submit"
          :disabled="isLoading"
          class="w-full bg-primary hover:bg-primary/90 text-primary-foreground font-semibold py-6 h-auto rounded-lg border border-primary/20"
        >
          {{ isLoading ? t('auth.forgot.verifying') : t('auth.forgot.submit') }}
        </Button>
      </form>
    </div>
  </div>
</template>
