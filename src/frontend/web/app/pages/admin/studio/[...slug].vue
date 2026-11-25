<script setup lang="ts">
definePageMeta({
  layout: false
})

// Reached through the client-side router: load the page from the server instead, where Nitro serves the studio.
window.location.href = '/admin/studio'
</script>

<template>
  <div class="flex h-screen w-full items-center justify-center bg-background text-foreground">
    <div class="text-center space-y-3">
      <div class="inline-block h-8 w-8 animate-spin rounded-full border-4 border-solid border-border border-r-transparent"></div>
      <p class="text-sm font-semibold text-muted-foreground">Redirecting to Better Auth Identity Studio...</p>
    </div>
  </div>
</template>
