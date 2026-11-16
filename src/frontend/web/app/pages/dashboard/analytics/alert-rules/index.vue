<script setup lang="ts">
/**
 * /dashboard/analytics/alert-rules has no list of its own: the rules are the "Rules & Alerts" tab
 * of Fleet Analytics. This route exists so the breadcrumb of a rule's page leads somewhere.
 */
definePageMeta({ layout: 'shadcn-dashboard' })
await navigateTo({ path: '/dashboard/analytics', query: { tab: 'rules-alerts' } }, { replace: true })
</script>

<template>
  <p class="text-sm text-muted-foreground" role="status">Opening the alert rules…</p>
</template>
