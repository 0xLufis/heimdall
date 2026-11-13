import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Ticket attachments live in the backend (multipart `file`, 10 MB); the BFF keeps no content.
const state = vi.hoisted(() => ({ user: { id: 'u-1', name: 'Tech', email: 't@x', role: 'technician' } as any }))
vi.mock('~~/server/utils/auth', () => ({
  auth: { api: { getSession: vi.fn(async () => ({ user: state.user, session: { token: 't', activeOrganizationId: 'org-a' } })) } }
}))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))
vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import uploadHandler from '~~/server/api/tickets/[id]/attachments.post'
import listHandler from '~~/server/api/tickets/[id]/attachments.get'
import deleteHandler from '~~/server/api/tickets/[id]/attachments/[attachmentId].delete'
import getTicketHandler from '~~/server/api/tickets/[id].get'
import { fromBackendAttachment, applyBackendAttachments } from '~~/server/utils/ticketAttachmentsBackend'
import { resetTicketsStore, findCachedTicket, SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'
import { dataUrlToBlob, ticketAttachmentFormData } from '~/utils/ticketAttachmentUpload'

const TICKET = '40404040-4040-4040-8040-404040404040'
const FILE = '50505050-5050-4050-8050-505050505050'
const STORED = { id: FILE, fileName: 'leak.png', contentType: 'image/png', sizeBytes: 3, sha256: 'ab', createdBy: 'Tech', createdAt: '2026-11-13T08:00:00Z', url: `/api/v1/tickets/${TICKET}/attachments/${FILE}` }

let calls: Array<{ url: string; opts: any }> = []

function multipart(parts: Array<{ name: string; filename?: string; type?: string; data: string }>) {
  const boundary = '----heimdalltest'
  const body = parts.map(p => `--${boundary}\r\nContent-Disposition: form-data; name="${p.name}"${p.filename ? `; filename="${p.filename}"` : ''}\r\n${p.type ? `Content-Type: ${p.type}\r\n` : ''}\r\n${p.data}\r\n`).join('') + `--${boundary}--\r\n`
  return { body, contentType: `multipart/form-data; boundary=${boundary}` }
}

function event(method: string, params: Record<string, string>, body?: { body: string; contentType: string }) {
  const headers: Record<string, string> = { cookie: 'better-auth.session_token=t.sig', ...(body ? { 'content-type': body.contentType, 'content-length': String(body.body.length) } : {}) }
  return { method, context: { params }, headers: new Headers(headers), node: { req: { method, url: '/api/x', headers }, res: {} }, path: '/api/x', _requestBody: body?.body } as any
}

beforeEach(() => {
  resetTicketsStore()
  calls = []
  process.env.BACKEND_API_URL = 'http://backend.test'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any = {}) => {
    calls.push({ url, opts })
    if (url.endsWith(`/tickets/${TICKET}`)) return { id: TICKET, organizationId: 'org-a', ticketNumber: 'TKT-000042', title: 'Leak', status: 'Open', priority: 'High' }
    if (url.endsWith('/comments')) return [{ id: 'c-1', ticketId: TICKET, author: 'Tech', content: 'photo', createdAt: '2026-11-13T08:01:00Z' }]
    if (url.endsWith(`/tickets/${TICKET}/attachments`) && (opts.method ?? 'GET') === 'GET') return [STORED]
    if (url.endsWith(`/tickets/${TICKET}/attachments`) && opts.method === 'POST') return STORED
    if (url.endsWith(`/attachments/${FILE}`) && opts.method === 'DELETE') return null
    throw Object.assign(new Error('404'), { response: { status: 404 } })
  }))
})
afterEach(() => vi.unstubAllGlobals())

describe('ticket attachments through the backend', () => {
  it('forwards the file as multipart `file` as the caller and remembers its comment', async () => {
    const res: any = await uploadHandler(event('POST', { id: TICKET }, multipart([
      { name: 'file', filename: 'leak.png', type: 'image/png', data: 'PNG' },
      { name: 'commentId', data: 'c-1' }
    ])))
    const upload = calls.find(c => c.opts.method === 'POST')!
    expect(upload.url).toBe(`http://backend.test/api/v1/tickets/${TICKET}/attachments`)
    expect(upload.opts.headers).toEqual({ Authorization: 'Bearer t', 'X-Organization-Id': 'org-a' })
    const sent = (upload.opts.body as FormData).get('file') as File
    expect(sent.name).toBe('leak.png')
    expect(await sent.text()).toBe('PNG')
    expect(res.attachment).toMatchObject({ id: FILE, commentId: 'c-1', url: `/api/tickets/${TICKET}/attachments/${FILE}`, fileSize: 3 })
    // No file content in the BFF cache, only the metadata and comment link.
    expect(findCachedTicket(SYSTEM_TICKET_SCOPE, TICKET)!.attachments[0]!.url).not.toContain('data:')

    // The ticket read lists the backend's attachments and puts the photo under its comment.
    const read: any = await getTicketHandler(event('GET', { id: TICKET }))
    expect(read.ticket.attachments.map((a: any) => a.id)).toEqual([FILE])
    expect(read.ticket.comments.find((c: any) => c.id === 'c-1').attachments.map((a: any) => a.id)).toEqual([FILE])
  })

  it('rejects a body without a file part and files over 10 MB', async () => {
    await expect(uploadHandler(event('POST', { id: TICKET }, multipart([{ name: 'commentId', data: 'c-1' }])))).rejects.toMatchObject({ statusCode: 400 })
    const big = multipart([{ name: 'file', filename: 'big.png', type: 'image/png', data: 'x' }])
    const ev = event('POST', { id: TICKET }, big)
    ev.node.req.headers['content-length'] = String(11 * 1024 * 1024)
    ev.headers.set('content-length', String(11 * 1024 * 1024))
    await expect(uploadHandler(ev)).rejects.toMatchObject({ statusCode: 413 })
    expect(calls.some(c => c.opts.method === 'POST')).toBe(false)
  })

  it('lists and deletes through the backend', async () => {
    const list: any = await listHandler(event('GET', { id: TICKET }))
    expect(list.attachments[0]).toMatchObject({ id: FILE, fileName: 'leak.png', contentType: 'image/png' })
    await expect(deleteHandler(event('DELETE', { id: TICKET, attachmentId: FILE }))).resolves.toEqual({ success: true })
    expect(calls.at(-1)).toMatchObject({ url: `http://backend.test/api/v1/tickets/${TICKET}/attachments/${FILE}`, opts: { method: 'DELETE' } })
    await expect(deleteHandler(event('DELETE', { id: TICKET, attachmentId: '../../admin' }))).rejects.toMatchObject({ statusCode: 404 })
  })

  it('maps the backend DTO with a BFF content URL and drops attachments deleted elsewhere from comments', () => {
    const a = fromBackendAttachment({ Id: FILE, FileName: 'x.pdf', ContentType: 'application/pdf', SizeBytes: 9, CreatedAt: 'now' }, TICKET)
    expect(a).toMatchObject({ id: FILE, fileName: 'x.pdf', fileSize: 9, url: `/api/tickets/${TICKET}/attachments/${FILE}` })
    const ticket: any = { attachments: [{ ...a, commentId: 'c-1' }], comments: [{ id: 'c-1', attachments: [a] }] }
    applyBackendAttachments(ticket, [])
    expect(ticket.attachments).toEqual([])
    expect(ticket.comments[0].attachments).toBeUndefined()
  })
})

describe('client upload helper', () => {
  it('turns a picked data URL back into a multipart file', async () => {
    const blob = dataUrlToBlob('data:image/png;base64,UE5H')!
    expect(blob.type).toBe('image/png')
    expect(await blob.text()).toBe('PNG')
    const form = ticketAttachmentFormData({ fileName: 'a.png', contentType: 'image/png', url: 'data:image/png;base64,UE5H' }, 'c-9')!
    expect((form.get('file') as File).name).toBe('a.png')
    expect(form.get('commentId')).toBe('c-9')
    expect(ticketAttachmentFormData({ fileName: 'a.png', contentType: 'image/png', url: '/api/tickets/x/attachments/y' })).toBeNull()
  })
})
