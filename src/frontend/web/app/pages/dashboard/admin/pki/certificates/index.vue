<script setup lang="ts">
/**
 * /dashboard/admin/pki/certificates has no list of its own: issued certificates are a panel of
 * Certificates & Trust. This route exists so the breadcrumb of a certificate's page leads somewhere.
 */
definePageMeta({ layout: 'shadcn-dashboard' })
await navigateTo('/dashboard/admin/pki', { replace: true })
</script>

<template>
  <p class="text-sm text-muted-foreground" role="status">Opening Certificates &amp; Trust…</p>
</template>
