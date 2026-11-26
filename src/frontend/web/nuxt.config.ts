import fs from 'node:fs'
import { fileURLToPath } from 'node:url'
import type { Nuxt } from 'nuxt/schema'
import tailwindcss from '@tailwindcss/vite'
import { resolveModuleFlagsFromEnv, parseEnvBoolean } from './app/utils/moduleFlags'
import { isNuxtDevtoolsEnabled, isDevFeaturesBuild } from './app/utils/devToolingFlags'

/**
 * Dev-only server routes (`server/dev/handlers`) and Nitro plugins (`server/dev/plugins`). Nitro does not
 * scan `server/dev/`: the `heimdall-dev-features` module below registers them in dev builds only, so a
 * production `nuxi build` contains none of them. A new dev route or plugin goes here, not under
 * `server/api` / `server/plugins` (CONTRIBUTING.md, "Dev features").
 */
const DEV_SERVER_HANDLERS: ReadonlyArray<{ route: string; method?: 'get' | 'post'; middleware?: boolean; file: string }> = [
  // Dev-server path shims (bundle paths, /swagger, DevTools VFS): a middleware on every request of `nuxi dev`.
  { route: '', middleware: true, file: 'devPathShims.ts' },
  { route: '/api/ad-mock/**:path', file: 'ad-mock.ts' },
  { route: '/api/simulator/**:action', file: 'simulator.ts' },
  { route: '/api/auth/sso/simulate', method: 'post', file: 'sso-simulate.post.ts' }
]
const DEV_NITRO_PLUGINS = ['ensureAdminUser.ts', 'terminalAuthNotice.ts']
const devServerFile = (dir: string, file: string) => fileURLToPath(new URL(`./server/dev/${dir}/${file}`, import.meta.url))

// https://nuxt.com/docs/api/configuration/nuxt-config
export default defineNuxtConfig({
  modules: [
    // Build-time dev and debug features (`__HEIMDALL_DEV__`, shared/heimdall-build.d.ts): `nuxi dev` builds
    // contain them, a production `nuxi build` does not (HEIMDALL_DEV_BUILD=true|false overrides). In a build
    // without them the dev routes and plugins are not registered, the constant is `false` in the app
    // (Vite define) and the BFF (Nitro replace) so the code behind it is dropped, and the runtime switches
    // (HEIMDALL_ENABLE_DEV, HEIMDALL_ENABLE_DEBUG, HEIMDALL_ENABLE_SIMULATION) default to off.
    // `just check-release-frontend` verifies the production output.
    function heimdallDevFeatures(_options: unknown, nuxt: Nuxt) {
      const devBuild = isDevFeaturesBuild(process.env, nuxt.options.dev)
      const literal = JSON.stringify(devBuild)
      nuxt.options.vite.define = { ...nuxt.options.vite.define, __HEIMDALL_DEV__: literal }
      nuxt.options.nitro.replace = { ...nuxt.options.nitro.replace, __HEIMDALL_DEV__: literal }
      if (devBuild) {
        for (const h of DEV_SERVER_HANDLERS) {
          nuxt.options.serverHandlers.push({ route: h.route, method: h.method, middleware: h.middleware, handler: devServerFile('handlers', h.file) })
        }
        nuxt.options.nitro.plugins = [...(nuxt.options.nitro.plugins || []), ...DEV_NITRO_PLUGINS.map(f => devServerFile('plugins', f))]
      } else {
        const config = nuxt.options.runtimeConfig
        config.enableDevFeatures = false
        config.enableDebugFeatures = false
        config.enableSimulation = false
        config.public.enableDevFeatures = false
        config.public.enableDebugFeatures = false
        config.public.enableSimulation = false
      }
    },
    '@nuxtjs/i18n',
    'shadcn-nuxt',
    '@nuxt/icon',
    '@vueuse/nuxt',
    '@nuxtjs/color-mode'
  ],
  // The app renders in the browser only. Nitro still runs (dev and production): it serves the HTML shell (with
  // the per-request runtime config, the colour-mode script and the security headers below), the BFF routes,
  // better-auth, the remote-desktop WebSocket relay and kiosk auth. Every page fetches its data client-side, and
  // the route guard validates the session in the browser (app/middleware/auth.global.ts). Until the JS has
  // loaded the shell shows app/spa-loading-template.html.
  ssr: false,
  imports: {
    dirs: [
      './app/lib'
    ]
  },
  // Opt-in (HEIMDALL_NUXT_DEVTOOLS=true): DevTools grows the Vite main process during long dev sessions.
  devtools: { enabled: isNuxtDevtoolsEnabled(process.env) },
  css: ['~/assets/css/tailwind.css'],
  colorMode: {
    classSuffix: '',
    preference: 'dark',
    fallback: 'dark'
  },
  spaLoadingTemplate: 'spa-loading-template.html',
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
      // noVNC goes through the BFF's authenticated relay instead of straight to the controller. Only a
      // default: server/plugins/remoteDesktopRuntimeConfig.ts sets it per page from the run-time
      // HEIMDALL_REMOTE_DESKTOP_GATEWAY, the switch the relay itself reads.
      remoteDesktopGateway: process.env.HEIMDALL_REMOTE_DESKTOP_GATEWAY === 'true',
      enableDevFeatures: parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEV) ?? (process.env.NODE_ENV !== 'production' && process.env.HEIMDALL_ENABLE_DEV !== 'false'),
      enableDebugFeatures: parseEnvBoolean(process.env.HEIMDALL_ENABLE_DEBUG) ?? parseEnvBoolean(process.env.HEIMDALL_DEBUG) ?? false,
      enableSimulation: parseEnvBoolean(process.env.HEIMDALL_ENABLE_SIMULATION) ?? (process.env.NODE_ENV !== 'production' && process.env.HEIMDALL_ENABLE_SIMULATION !== 'false'),
      enableTicketing: resolveModuleFlagsFromEnv(process.env).enableTicketing,
      enableInventory: resolveModuleFlagsFromEnv(process.env).enableInventory,
      enableTelemetry: resolveModuleFlagsFromEnv(process.env).enableTelemetry
    }
  },
  sourcemap: {
    server: process.env.NODE_ENV === 'development',
    client: process.env.NODE_ENV === 'development'
  },
  future: {
    compatibilityVersion: 4
  },
  experimental: {
    appManifest: false
  },
  compatibilityDate: '2025-07-15',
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
          'Content-Security-Policy': 'default-src \'self\'; frame-src \'self\' data: blob:; script-src \'self\' \'unsafe-inline\' \'unsafe-eval\'; worker-src \'self\' blob:; style-src \'self\' \'unsafe-inline\' https://fonts.googleapis.com; font-src \'self\' data: https://fonts.gstatic.com; img-src \'self\' data: blob:; connect-src \'self\' ws: wss: http: https:; frame-ancestors \'self\'; base-uri \'self\'; object-src \'none\'; form-action \'self\';',
          'X-Content-Type-Options': 'nosniff',
          'X-Frame-Options': 'SAMEORIGIN',
          'Referrer-Policy': 'strict-origin-when-cross-origin'
        }
      }
    }
  },
  vite: {
    plugins: [
      tailwindcss()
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
        'vue-sonner',
        'wasmoon'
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
  },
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
  shadcn: {
    prefix: '',
    componentDir: './app/components/ui'
  }
})
