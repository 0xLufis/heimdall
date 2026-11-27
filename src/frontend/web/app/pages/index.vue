<script setup lang="ts">
// Industrial landing page for Heimdall
import { useAppI18n } from '~/composables/useAppI18n'
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
</script>

<template>
  <div class="min-h-screen flex flex-col bg-background text-foreground">
    <header class="border-b border-border">
      <div class="max-w-5xl mx-auto px-4 sm:px-6 h-14 flex items-center justify-between">
        <div class="flex items-center gap-2.5">
          <div class="size-8 rounded-lg bg-primary text-primary-foreground flex items-center justify-center font-semibold" aria-hidden="true">H</div>
          <span class="text-lg font-semibold tracking-tight">Heimdall</span>
        </div>
        <div class="flex items-center gap-2">
          <LanguageSwitcher />
          <NuxtLink to="/auth/login" class="inline-flex items-center h-8 px-3 rounded-md bg-primary text-primary-foreground text-sm font-medium hover:bg-primary/90">
            {{ t('auth.signIn.title') }}
          </NuxtLink>
        </div>
      </div>
    </header>

    <main class="flex-1">
      <section class="max-w-5xl mx-auto px-4 sm:px-6 py-14 sm:py-20">
        <h1 class="text-3xl sm:text-4xl font-semibold tracking-tight max-w-2xl">{{ t('auth.landing.title') }}</h1>
        <p class="mt-4 text-base text-muted-foreground max-w-2xl">
          {{ t('auth.landing.intro') }}
        </p>
        <div class="mt-8 flex flex-wrap gap-3">
          <NuxtLink to="/dashboard" class="inline-flex items-center h-10 px-4 rounded-md bg-primary text-primary-foreground text-sm font-medium hover:bg-primary/90">{{ t('auth.landing.openDashboard') }}</NuxtLink>
        </div>
      </section>

      <section class="border-t border-border">
        <dl class="max-w-5xl mx-auto px-4 sm:px-6 py-12 grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-x-8 gap-y-8">
          <div>
            <dt class="text-sm font-semibold">{{ t('auth.landing.tickets') }}</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">{{ t('auth.landing.ticketsText') }}</dd>
          </div>
          <div>
            <dt class="text-sm font-semibold">{{ t('auth.landing.machines') }}</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">{{ t('auth.landing.machinesText') }}</dd>
          </div>
          <div>
            <dt class="text-sm font-semibold">{{ t('auth.landing.telemetry') }}</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">{{ t('auth.landing.telemetryText') }}</dd>
          </div>
          <div>
            <dt class="text-sm font-semibold">{{ t('auth.landing.inventory') }}</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">{{ t('auth.landing.inventoryText') }}</dd>
          </div>
        </dl>
      </section>
    </main>

    <footer class="border-t border-border">
      <div class="max-w-5xl mx-auto px-4 sm:px-6 py-6 text-xs text-muted-foreground">Heimdall</div>
    </footer>
  </div>
</template>
