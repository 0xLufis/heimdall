// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { createServer, request, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { createApp, createRouter, defineEventHandler, readBody, readMultipartFormData, readRawBody } from 'h3'
import { toNodeListener } from 'h3'

/**
 * Security review r10 D-3: the r9 limit covered only the proxies. Every other BFF route read its body with h3's
 * `readBody` / `readMultipartFormData`, which buffer without a limit, and a chunked body (no Content-Length) got past
 * the routes' own length checks, some of them before sign-in (OCSP, the automation routes). The body-limit middleware
 * now caps every route's body on the stream.
 */
let bff: Server
let port = 0
let bodyLimit: typeof import('~~/server/middleware/05.requestBodyLimit')
const seen: Array<{ route: string, bytes: number }> = []

beforeEach(async () => {
  seen.length = 0
  bodyLimit = await import('~~/server/middleware/05.requestBodyLimit')
  const router = createRouter()
  router.post('/api/v1/certificatemanagement/ocsp', defineEventHandler(async (e) => {
    const raw = await readRawBody(e, false)
    seen.push({ route: 'ocsp', bytes: raw?.length ?? 0 })
    return { ok: true }
  }))
  router.post('/api/v1/automation/security-groups/evaluate', defineEventHandler(async (e) => {
    const body = await readBody(e)
    seen.push({ route: 'evaluate', bytes: JSON.stringify(body).length })
    return { ok: true }
  }))
  router.post('/api/tickets/:id/attachments', defineEventHandler(async (e) => {
    const parts = await readMultipartFormData(e)
    seen.push({ route: 'attachments', bytes: parts?.[0]?.data.length ?? 0 })
    return { ok: true }
  }))
  router.post('/api/tickets/:id/comments', defineEventHandler(async (e) => {
    const first = await readRawBody(e, false)
    const again = await readBody(e)
    seen.push({ route: 'comments', bytes: (first?.length ?? 0) + (again ? 0 : 1) })
    return { ok: true }
  }))
  const app = createApp()
  app.use(bodyLimit.default)
  app.use(router)
  bff = createServer(toNodeListener(app))
  await new Promise<void>(r => bff.listen(0, '127.0.0.1', () => r()))
  port = (bff.address() as AddressInfo).port
})

afterEach(async () => {
  bff.closeAllConnections()
  await new Promise(r => bff.close(() => r(null)))
})

/** POSTs `total` bytes in 64 KiB chunks with `Transfer-Encoding: chunked` (no Content-Length); the status, or 0 when the server closed the connection first. */
function postChunked(path: string, total: number, contentType: string, prefix = '', suffix = ''): Promise<number> {
  return new Promise((resolve) => {
    const req = request({ host: '127.0.0.1', port, method: 'POST', path, headers: { 'content-type': contentType, 'transfer-encoding': 'chunked' } }, (res) => {
      res.resume()
      res.on('end', () => resolve(res.statusCode || 0))
    })
    req.on('error', () => resolve(0))
    let sent = 0
    req.write(prefix)
    const chunk = Buffer.alloc(64 * 1024, 0x61)
    const pump = () => {
      while (sent < total) {
        sent += chunk.length
        if (!req.write(chunk)) {
          req.once('drain', pump)
          return
        }
      }
      req.end(suffix)
    }
    pump()
  })
}

describe('BFF route bodies are limited on the stream (r10 D-3)', () => {
  it('answers 413 to a chunked OCSP body over 64 KiB (no sign-in needed there) without buffering it', async () => {
    expect(await postChunked('/api/v1/certificatemanagement/ocsp', 2 * 1024 * 1024, 'application/ocsp-request')).toBe(413)
    expect(seen).toEqual([])
  })

  it('answers 413 to a chunked 2 MB automation body (read before the key check)', async () => {
    expect(await postChunked('/api/v1/automation/security-groups/evaluate', 2 * 1024 * 1024, 'application/json', '{"x":"', '"}')).toBe(413)
    expect(seen).toEqual([])
  })

  it('answers 413 to a declared Content-Length over the limit before reading anything', async () => {
    const status = await new Promise<number>((resolve) => {
      const req = request({ host: '127.0.0.1', port, method: 'POST', path: '/api/v1/automation/security-groups/evaluate', headers: { 'content-type': 'application/json', 'content-length': String(50 * 1024 * 1024) } }, (res) => {
        res.resume()
        res.on('end', () => resolve(res.statusCode || 0))
      })
      req.on('error', () => resolve(0))
      req.write('{')
    })
    expect(status).toBe(413)
  })

  it('still reads a chunked body within the limit, also twice in one route', async () => {
    expect(await postChunked('/api/v1/automation/security-groups/evaluate', 128 * 1024, 'application/json', '{"x":"', '"}')).toBe(200)
    expect(seen[0]).toMatchObject({ route: 'evaluate' })
    expect(await postChunked('/api/tickets/t1/comments', 64 * 1024, 'application/json', '{"content":"', '"}')).toBe(200)
    expect(seen[1]!.bytes).toBeGreaterThan(64 * 1024)
  })

  it('gives ticket attachments their 10 MB limit, not the 1 MiB default', async () => {
    const boundary = 'x-boundary'
    const head = `--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="a.log"\r\nContent-Type: text/plain\r\n\r\n`
    const tail = `\r\n--${boundary}--\r\n`
    expect(await postChunked('/api/tickets/t1/attachments', 3 * 1024 * 1024, `multipart/form-data; boundary=${boundary}`, head, tail)).toBe(200)
    expect(seen[0]!.bytes).toBeGreaterThan(3 * 1024 * 1024 - 1)
    expect(await postChunked('/api/tickets/t1/attachments', 11 * 1024 * 1024, `multipart/form-data; boundary=${boundary}`, head, tail)).toBe(413)
  })

  it('leaves the streaming proxies to their own limits', () => {
    expect(bodyLimit.routeBodyLimit('/api/v1/tickets')).toBeNull()
    expect(bodyLimit.routeBodyLimit('/hubs/maintenance')).toBeNull()
    expect(bodyLimit.routeBodyLimit('/api/integrations/task-trackers/webhooks/abc')).toBeNull()
    expect(bodyLimit.routeBodyLimit('/api/auth/sign-in/email')).toBe(1024 * 1024)
    expect(bodyLimit.routeBodyLimit('/admin/studio/api/users')).toBe(1024 * 1024)
    expect(bodyLimit.routeBodyLimit('/api/V1/CertificateManagement/ocsp')).toBe(64 * 1024)
  })
})
