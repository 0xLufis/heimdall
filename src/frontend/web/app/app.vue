<script setup lang="ts">
import { onMounted } from 'vue'
import GlobalContextMenu from '~/components/common/GlobalContextMenu.vue'
import Toaster from '~/components/ui/sonner/Sonner.vue'

useHead({
  title: 'Heimdall - Maintenance & Telemetry',
  link: [
    { rel: 'manifest', href: '/manifest.json' },
    { rel: 'apple-touch-icon', href: '/icons/icon-192x192.png' }
  ],
  meta: [
    { name: 'theme-color', content: '#0c0e12' },
    { name: 'mobile-web-app-capable', content: 'yes' },
    { name: 'apple-mobile-web-app-capable', content: 'yes' },
    { name: 'apple-mobile-web-app-status-bar-style', content: 'black-translucent' }
  ]
})

onMounted(() => {
  if (typeof window !== 'undefined' && 'serviceWorker' in navigator) {
    if (import.meta.dev) {
      // In development mode, unregister active service workers and purge stale caches
      navigator.serviceWorker.getRegistrations().then((registrations) => {
        for (const reg of registrations) {
          reg.unregister()
        }
      })
      if (typeof caches !== 'undefined') {
        caches.keys().then((keys) => {
          for (const key of keys) {
            caches.delete(key)
          }
        })
      }
    } else if (process.env.NODE_ENV !== 'test') {
      navigator.serviceWorker.register('/sw.js').catch((err) => {
        console.warn('Service worker registration failed:', err)
      })
    }
  }
})
</script>

<template>
  <NuxtLayout>
    <NuxtPage />
  </NuxtLayout>
  <GlobalContextMenu />
  <!-- Bottom right: top right covered the page header's primary actions and the header of an open sheet for the
       toast's lifetime. On a phone (< 600 px) vue-sonner spans the width at the same (bottom) edge; the offsets keep
       it clear of the screen edge and the home indicator. -->
  <Toaster
    position="bottom-right"
    richColors
    :offset="{ bottom: '16px', right: '16px' }"
    :mobileOffset="{ bottom: 'calc(16px + env(safe-area-inset-bottom))', left: '16px', right: '16px' }"
  />
</template>
