import fs from 'node:fs'
import { defineEventHandler, getRequestURL, sendRedirect, setResponseHeader } from 'h3'
import { backendBaseUrl } from '../../utils/backendBaseUrl'

/**
 * Dev-server path shims (dev builds only: registered as a middleware by the dev-features module in nuxt.config.ts,
 * never part of a production build). A production build has hashed `/_nuxt/` assets and no Swagger UI (the backend
 * serves it only in dev builds with dev features on), so none of this applies there.
 * - Docker / host bundle paths: a tab opened against the dev container (`/app`) or the host checkout asks for the
 *   other one's Vite paths after a switch; they are redirected.
 * - `/swagger`, `/api-docs`: redirected to the backend's Swagger UI on this host, at the backend's port
 *   (`BACKEND_API_URL`, 5099 by default).
 * - `/_vfs`: Nuxt DevTools' virtual file system from the Docker bridge address.
 */

const isDocker = fs.existsSync('/.dockerenv') || process.cwd().startsWith('/app')
const appRoot = process.cwd()

export default defineEventHandler((event) => {
  const url = getRequestURL(event)
  const pathname = url.pathname

  if (isDocker) {
    // 1. Inside Docker: catch legacy host-path requests for the Nuxt entry bundle
    if (
      pathname.includes('node_modules/nuxt/dist/app/entry.async.js') &&
      !pathname.startsWith('/_nuxt/app/')
    ) {
      return sendRedirect(event, '/_nuxt/app/node_modules/nuxt/dist/app/entry.async.js', 302)
    }

    // 2. Catch any host-prefixed Vite/Nuxt resource paths (e.g. /_nuxt/home/lufis/.../frontend/...)
    if (pathname.startsWith('/_nuxt/home/')) {
      const correctedPath = pathname.replace(/^\/_nuxt\/home\/[^/]+\/Projects\/[^/]+\/[^/]+\/frontend\/[^/]+/, '/_nuxt/app')
      if (correctedPath !== pathname) {
        return sendRedirect(event, correctedPath, 302)
      }
    }
  } else {
    // 1. On Host: catch stale container /_nuxt/app/ requests from cached tabs and map to host root
    if (pathname.startsWith('/_nuxt/app/')) {
      const correctedPath = pathname.replace('/_nuxt/app', `/_nuxt${appRoot}`)
      if (correctedPath !== pathname) {
        return sendRedirect(event, correctedPath, 302)
      }
    }
  }

  // 3. Redirect /swagger and /api-docs to backend Swagger UI
  if (
    pathname === '/swagger' ||
    pathname.startsWith('/swagger/') ||
    pathname === '/api-docs' ||
    pathname.startsWith('/api-docs/')
  ) {
    const backendPort = new URL(backendBaseUrl()).port || '5099'
    setResponseHeader(event, 'X-Heimdall-Dev', 'swagger-redirect')
    return sendRedirect(event, `http://${url.hostname}:${backendPort}/swagger`, 302)
  }

  // 4. Allow Docker container bridge IP for DevTools Virtual File System (VFS) inspection
  if (pathname === '/_vfs.json' || pathname.startsWith('/_vfs/')) {
    event.context.clientAddress = '127.0.0.1'
    if (event.node?.req?.socket) {
      try {
        Object.defineProperty(event.node.req.socket, 'remoteAddress', {
          value: '127.0.0.1',
          configurable: true,
          writable: true
        })
      } catch {
        // Continue if socket cannot be modified
      }
    }
  }
})
