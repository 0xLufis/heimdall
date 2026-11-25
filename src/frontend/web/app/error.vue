<script setup lang="ts">
import { computed } from 'vue'
import type { NuxtError } from '#app'
import { Button } from '~/components/ui/button'
import { SESSION_CHECK_FAILED_STATUS } from '~/utils/sessionCheck'

/**
 * The app's error page (Nuxt renders it for a fatal error or an aborted first navigation). A failed session
 * check (503 from the route guard, app/middleware/auth.global.ts) offers a retry: the sign-in service or its
 * database did not answer, which is not a sign-out. Other errors (404, a crashed page) offer the way back.
 */
const props = defineProps<{ error: NuxtError }>()

const status = computed(() => props.error?.statusCode ?? 500)
const isSessionCheck = computed(() => status.value === SESSION_CHECK_FAILED_STATUS)
const title = computed(() => {
  if (isSessionCheck.value) return 'Session check failed'
  if (status.value === 404) return 'Page not found'
  return 'Something went wrong'
})
const detail = computed(() => props.error?.message || props.error?.statusMessage || '')

useHead({ title: computed(() => `${title.value} - Heimdall`) })

/** Loads the requested page again (a full reload re-runs the session check). */
function retry() {
  window.location.reload()
}

function goHome() {
  void clearError({ redirect: '/dashboard' })
}
</script>

<template>
  <main class="min-h-screen flex items-center justify-center bg-background text-foreground p-6">
    <div class="w-full max-w-md rounded-lg border border-border bg-card p-6 shadow-sm space-y-4" role="alert">
      <p class="text-sm font-mono text-muted-foreground">
        {{ status }}
      </p>
      <h1 class="text-xl font-semibold">
        {{ title }}
      </h1>
      <p v-if="detail" class="text-sm text-muted-foreground break-words">
        {{ detail }}
      </p>
      <div class="flex gap-2">
        <Button v-if="isSessionCheck" @click="retry">
          Try again
        </Button>
        <Button v-else variant="outline" @click="goHome">
          Back to the dashboard
        </Button>
      </div>
    </div>
  </main>
</template>
