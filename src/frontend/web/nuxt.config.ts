import fs from 'node:fs'
import tailwindcss from '@tailwindcss/vite'
import { resolveModuleFlagsFromEnv, parseEnvBoolean } from './app/utils/moduleFlags'
import { isNuxtDevtoolsEnabled } from './app/utils/devToolingFlags'

// https://nuxt.com/docs/api/configuration/nuxt-config
export default defineNuxtConfig({
  compatibilityDate: '2025-07-15',
  future: {
    compatibilityVersion: 4
  },
  // Opt-in (HEIMDALL_NUXT_DEVTOOLS=true): DevTools grows the Vite main process during long dev sessions.
  devtools: { enabled: isNuxtDevtoolsEnabled(process.env) },
  sourcemap: {
    server: process.env.NODE_ENV === 'development',
    client: process.env.NODE_ENV === 'development'
  },
  ssr: true,
  css: ['~/assets/css/tailwind.css'],
  vite: {
    plugins: [
      tailwindcss(),
    ],
    build: {
      modulePreload: {
        polyfill: false
      }
    },
    // Pre-bundle every dependency a page reaches only lazily (a route chunk or dynamic import): Vite
    // otherwise discovers it on the first visit of that page, re-optimizes, and force-reloads the
    // browser, which drops a navigation in flight (a sidebar click lost; seen in the e2e suites on a
    // cold dev server). The list is what dev servers reported as "new dependencies optimized".
    optimizeDeps: {
      include: [
        '@microsoft/signalr',
        '@novnc/novnc',
        'better-auth/client/plugins',
        'better-auth/plugins/admin/access',
        'better-auth/vue',
        'class-variance-authority',
        'clsx',
        'dxf-parser',
        'idb',
        'jsqr',
        'lucide-vue-next',
        'qrcode',
        'reka-ui',
        'tailwind-merge',
        'three',
        'three/examples/jsm/controls/OrbitControls.js',
        'three/examples/jsm/loaders/GLTFLoader.js',
        'vue-sonner'
      ]
    },
    server: {
      allowedHosts: true,
      hmr: {
        overlay: false
      },
      proxy: {
        '/hubs': {
          target: process.env.BACKEND_API_URL || 'http://localhost:5099',
          ws: true,
          changeOrigin: true
        }
      }
    }
  },
  experimental: {
    payloadExtraction: false,
    appManifest: false
  },
  modules: [
    '@nuxtjs/i18n',
    'shadcn-nuxt',
    '@nuxt/icon',
    '@vueuse/nuxt',
    '@nuxtjs/color-mode'
  ],
  i18n: {
    locales: [
      { code: 'en', language: 'en-US', name: 'English', file: 'en.json' },
      { code: 'hu', language: 'hu-HU', name: 'Magyar', file: 'hu.json' }
    ],
    defaultLocale: 'en',
    strategy: 'no_prefix',
    detectBrowserLanguage: {
      useCookie: true,
      cookieKey: 'heimdall_locale',
      redirectOn: 'root',
      alwaysRedirect: false,
      fallbackLocale: 'en'
    }
  },
  colorMode: {
    classSuffix: '',
    preference: 'dark',
    fallback: 'dark'
  },
  shadcn: {
    prefix: '',
    componentDir: './app/components/ui'
  },
  imports: {
    dirs: [
      './app/lib'
    ]
  },
  runtimeConfig: {
    databaseUrl: process.env.DATABASE_URL,
    enableDevFeatures: parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEV) ?? (process.env.NODE_ENV !== 'production' && process.env.HEIMDALL_ENABLE_DEV !== 'false'),
    enableDebugFeatures: parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEBUG) ?? parseEnvBoolean(process.env.HEIMDALL_DEBUG) ?? false,
    enableSimulation: parseEnvBoolean(process.env.HEIMDALL_ENABLE_SIMULATION) ?? (process.env.NODE_ENV !== 'production' && process.env.HEIMDALL_ENABLE_SIMULATION !== 'false'),
    enableTicketing: resolveModuleFlagsFromEnv(process.env).enableTicketing,
    enableInventory: resolveModuleFlagsFromEnv(process.env).enableInventory,
    enableTelemetry: resolveModuleFlagsFromEnv(process.env).enableTelemetry,
    public: {
      signalrHubUrl: process.env.SIGNALR_HUB_URL || (process.env.NODE_ENV !== 'production' ? 'http://localhost:5099/hubs/maintenance' : '/hubs/maintenance'),
      // noVNC goes through the BFF's authenticated relay instead of straight to the controller.
      remoteDesktopGateway: process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY === 'true',
      enableDevFeatures: parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEV) ?? (process.env.NODE_ENV !== 'production' && process.env.HEIMDALL_ENABLE_DEV !== 'false'),
      enableDebugFeatures: parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEBUG) ?? parseEnvBoolean(process.env.HEIMDALL_DEBUG) ?? false,
      enableSimulation: parseEnvBoolean(process.env.HEIMDALL_ENABLE_SIMULATION) ?? (process.env.NODE_ENV !== 'production' && process.env.HEIMDALL_ENABLE_SIMULATION !== 'false'),
      enableTicketing: resolveModuleFlagsFromEnv(process.env).enableTicketing,
      enableInventory: resolveModuleFlagsFromEnv(process.env).enableInventory,
      enableTelemetry: resolveModuleFlagsFromEnv(process.env).enableTelemetry
    }
  },
  nitro: {
    // WebSocket routes (crossws): the remote-desktop gateway (server/api/remote-desktop/[controllerId].ts).
    experimental: {
      websocket: true
    },
    // Ensure the pg module is externalized correctly for the server to avoid driver issues
    externals: {
      external: ['pg'],
      trace: false
    },
    routeRules: {
      '/**': {
        headers: {
          'Content-Security-Policy': "default-src 'self'; frame-src 'self' data: blob:; script-src 'self' 'unsafe-inline' 'unsafe-eval'; worker-src 'self' blob:; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' data: https://fonts.gstatic.com; img-src 'self' data: blob:; connect-src 'self' ws: wss: http: https:;",
          'X-Content-Type-Options': 'nosniff',
          'X-Frame-Options': 'SAMEORIGIN',
          'Referrer-Policy': 'strict-origin-when-cross-origin'
        }
      }
    }
  },
  hooks: {
    'vite:extendConfig'(config) {
      // Nuxt always provides the plugin list here (the config object is read-only in Nuxt 4).
      if (!config.plugins) return
      config.plugins.push({
        name: 'legacy-host-redirect',
        configureServer(server) {
          server.middlewares.use((req, res, next) => {
            if (!req.url) return next()

            const isDocker = fs.existsSync('/.dockerenv') || process.cwd().startsWith('/app')
            const appRoot = process.cwd()

            if (isDocker) {
              // Catch legacy host-path requests for the Nuxt entry bundle inside Docker
              if (
                req.url.includes('node_modules/nuxt/dist/app/entry.async.js') &&
                !req.url.startsWith('/_nuxt/app/')
              ) {
                res.writeHead(302, { Location: '/_nuxt/app/node_modules/nuxt/dist/app/entry.async.js' })
                return res.end()
              }

              // Catch any host-prefixed Vite/Nuxt resource paths inside Docker
              if (req.url.startsWith('/_nuxt/home/')) {
                const correctedPath = req.url.replace(/^\/_nuxt\/home\/[^/]+\/Projects\/[^/]+\/[^/]+\/frontend\/[^/]+/, '/_nuxt/app')
                if (correctedPath !== req.url) {
                  res.writeHead(302, { Location: correctedPath })
                  return res.end()
                }
              }
            } else {
              // On Host: redirect stale container /_nuxt/app/ requests to the host root path
              if (req.url.startsWith('/_nuxt/app/')) {
                const correctedPath = req.url.replace('/_nuxt/app', `/_nuxt${appRoot}`)
                if (correctedPath !== req.url) {
                  res.writeHead(302, { Location: correctedPath })
                  return res.end()
                }
              }
            }

            // Allow container bridge IP for DevTools virtual file system
            if (req.url && (req.url === '/_vfs.json' || req.url.startsWith('/_vfs'))) {
              if (req.socket) {
                try {
                  Object.defineProperty(req.socket, 'remoteAddress', {
                    value: '127.0.0.1',
                    configurable: true,
                    writable: true
                  })
                } catch {
                  // Read-only socket property on this Node version: DevTools VFS then stays host-only.
                }
              }
            }
            next()
          })
        }
      })
    },
    'nitro:init'(nitro: any) {
      nitro.options.devHandlers = nitro.options.devHandlers || []
      nitro.options.devHandlers.unshift({
        route: '/_vfs',
        handler: (event: any) => {
          if (event.node?.req?.socket) {
            try {
              Object.defineProperty(event.node.req.socket, 'remoteAddress', {
                value: '127.0.0.1',
                configurable: true,
                writable: true
              })
            } catch {
              // Read-only socket property on this Node version: DevTools VFS then stays host-only.
            }
          }
        }
      })
    }
  }
})
