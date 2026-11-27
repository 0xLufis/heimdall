<script setup lang="ts">
import { useAppI18n } from '~/composables/useAppI18n'
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

defineProps<{
  reverse?: boolean
}>()
</script>

<template>
  <div
    class="relative flex items-center justify-center px-4 h-dvh lg:max-w-none lg:px-0"
    :class="{ 'flex-row-reverse': reverse }"
  >
    <!-- The sign-in pages come before any setting: the language can be switched here. -->
    <div class="absolute top-3 right-3 z-30">
      <LanguageSwitcher />
    </div>
    <div class="relative hidden h-full flex-1 flex-col bg-card border-r border-border p-10 text-foreground lg:flex">
      <div class="absolute inset-0 bg-muted/20" />
      <div class="relative z-20 flex items-center text-xl font-bold tracking-tight">
        <div class="w-8 h-8 bg-primary rounded-lg flex items-center justify-center text-primary-foreground font-semibold mr-3">H</div>
        Heimdall
      </div>
      <div class="relative z-20 mt-auto">
        <p class="text-base text-muted-foreground max-w-md">
          {{ t('auth.brand.tagline') }}
        </p>
      </div>
    </div>
    <div class="mx-auto flex-1 lg:p-8">
      <slot />
    </div>
  </div>
</template>

<style scoped>

</style>
