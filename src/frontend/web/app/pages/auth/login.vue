<script setup lang="ts">
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

/**
 * Defines the page metadata.
 * Sets the layout to `false` to use a custom layout provided by `LayoutAuth`.
 */
definePageMeta({
  layout: false
})
</script>

<template>
  <!--
    Login page layout using the Auth layout component.
    The `reverse` prop is used to control the visual layout direction.
  -->
  <LayoutAuth reverse>
    <div class="grid mx-auto max-w-sm gap-6">
      <div class="grid gap-2 text-center">
        <h1 class="text-3xl font-bold tracking-tight">
          {{ t('auth.signIn.title') }}
        </h1>
        <p class="text-balance text-sm text-muted-foreground">
          {{ t('auth.signIn.subtitle') }}
        </p>
      </div>
      <!--
        The authentication sign-in form component.
        Handles email/username and password input, as well as social logins.
      -->
      <AuthSignIn />
    </div>
  </LayoutAuth>
</template>
