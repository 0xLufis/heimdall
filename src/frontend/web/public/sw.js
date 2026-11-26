// Heimdall PWA Service Worker: offline app shell and static files, background sync
// v3 (security review r10 D-2): v2 stored every `GET /api/*` answer and Identity Studio's API (session tokens) and
// served them to whoever used the browser next. Activating v3 deletes that cache.
const CACHE_NAME = 'heimdall-maintenance-v3'
const STATIC_ASSETS = [
  '/manifest.json',
  '/favicon.ico',
  '/icons/icon-192x192.png',
  '/icons/icon-512x512.png'
]

// Never handled, never cached: every answer under these carries a user's data or credentials (the BFF and backend
// APIs, Better-Auth, Identity Studio and its API, SignalR). Offline ticket reads come from IndexedDB
// (OfflineQueueMaintenanceProvider), not from this cache.
const NETWORK_ONLY_PREFIXES = ['/api/', '/admin/', '/hubs/']

// Vite dev server resources, HMR, DevTools and source maps
const BYPASS_PREFIXES = ['/_nuxt/', '/@vite', '/@fs', '/@id', '/__nuxt_devtools__', '/__vite_ping']

function isNetworkOnly(url) {
  const path = url.pathname.toLowerCase()
  return path === '/api' || path === '/admin' || path === '/hubs' ||
    NETWORK_ONLY_PREFIXES.some((prefix) => path.startsWith(prefix))
}

// Service Worker Installation: Pre-cache core shell static assets
self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => {
      return cache.addAll(STATIC_ASSETS).catch((err) => {
        console.warn('Pre-caching static assets non-critical failure:', err)
      })
    }).then(() => self.skipWaiting())
  )
})

// Service Worker Activation: Clean up old cache versions
self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((cacheNames) => {
      return Promise.all(
        cacheNames.map((name) => {
          if (name !== CACHE_NAME) {
            return caches.delete(name)
          }
        })
      )
    }).then(() => self.clients.claim())
  )
})

self.addEventListener('fetch', (event) => {
  const { request } = event
  if (request.method !== 'GET') return
  const url = new URL(request.url)
  if (url.origin !== self.location.origin) return
  if (BYPASS_PREFIXES.some((prefix) => url.pathname.startsWith(prefix)) || url.pathname.includes('hot-update')) return
  if (isNetworkOnly(url)) return
  // A query string can carry a credential (the kiosk's `?token=`): never stored, never answered from the cache.
  if (url.search) return

  // HTML document navigations (the SPA shell): network first, the cached shell when offline
  if (request.mode === 'navigate') {
    event.respondWith(
      fetch(request)
        .then((networkResponse) => {
          if (networkResponse && networkResponse.status === 200) {
            const responseClone = networkResponse.clone()
            caches.open(CACHE_NAME).then((cache) => cache.put(request, responseClone))
          }
          return networkResponse
        })
        .catch(async () => {
          const cached = await caches.match(request)
          if (cached) return cached
          return caches.match('/')
        })
    )
    return
  }

  // Static files (icons, fonts, plant DXF layouts): cache first, network fallback
  event.respondWith(
    caches.match(request).then((cached) => {
      if (cached) return cached
      return fetch(request).then((networkResponse) => {
        if (networkResponse && networkResponse.status === 200) {
          const responseClone = networkResponse.clone()
          caches.open(CACHE_NAME).then((cache) => cache.put(request, responseClone))
        }
        return networkResponse
      })
    })
  )
})

// Background Sync Handler for Offline Ticket Submissions
self.addEventListener('sync', (event) => {
  if (event.tag === 'sync-tickets') {
    event.waitUntil(syncOfflineTickets())
  }
})

async function syncOfflineTickets() {
  try {
    const clients = await self.clients.matchAll()
    for (const client of clients) {
      client.postMessage({ type: 'SYNC_OFFLINE_TICKETS' })
    }
  } catch (err) {
    console.error('Error during Service Worker background sync:', err)
  }
}
