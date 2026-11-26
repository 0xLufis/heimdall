import type { H3Event } from 'h3'
import { containsAddress, parseAddressList } from './addressList'

/**
 * `X-Forwarded-For` for calls the BFF makes to the backend on behalf of a request.
 *
 * The backend's rate limiter partitions callers by client address: it takes the right-most entry of
 * `X-Forwarded-For` that is not a trusted proxy (`RateLimiting:TrustedProxies`, where the BFF is
 * listed). Without the header every relayed request counts against the BFF's own address.
 *
 * What is appended is the address of the socket the request arrived on, never a header value: that
 * is the one address the BFF knows first-hand. The chain the client sent is kept to its left (a
 * reverse proxy in front of the BFF appends the real client there, and the operator lists that
 * proxy as trusted too), so a browser that invents the header only adds entries the backend's
 * right-most rule never reaches. The kept chain is reduced to address-shaped entries and to its
 * last few, so nothing else can be smuggled into the header.
 */

const MAX_FORWARDED_ENTRIES = 8
const ADDRESS_SHAPE = /^[0-9A-Fa-f:.]{2,45}$/

/** `::ffff:10.0.0.7` (an IPv4 peer on a dual-stack socket) -> `10.0.0.7`. */
export function normalizePeerAddress(address: string | null | undefined): string {
  const value = String(address ?? '').trim()
  const mapped = /^::ffff:(\d{1,3}(?:\.\d{1,3}){3})$/i.exec(value)
  return mapped ? mapped[1]! : value
}

/** The address-shaped entries of a received `X-Forwarded-For`, oldest first, at most the last few. */
export function forwardedChain(header: string | string[] | null | undefined): string[] {
  const raw = Array.isArray(header) ? header.join(',') : String(header ?? '')
  return raw.split(',').map(entry => entry.trim()).filter(entry => ADDRESS_SHAPE.test(entry)).slice(-MAX_FORWARDED_ENTRIES)
}

/**
 * The header value for a backend call made for this request: the received chain plus the peer
 * address of the request's socket; `null` when the event has no socket (internal calls, tests).
 */
export function clientForwardedFor(event: H3Event | null | undefined): string | null {
  const req = event?.node?.req
  const peer = normalizePeerAddress(req?.socket?.remoteAddress)
  if (!peer || !ADDRESS_SHAPE.test(peer)) return null
  return [...forwardedChain(req?.headers?.['x-forwarded-for']), peer].join(', ')
}

/** `{ 'X-Forwarded-For': ... }` for the request, or `{}` when its peer address is unknown. */
export function forwardedForHeaders(event: H3Event | null | undefined): Record<string, string> {
  const value = clientForwardedFor(event)
  return value ? { 'X-Forwarded-For': value } : {}
}

/**
 * The address of the client a request comes from, for per-client limits and allow-lists: the socket peer, or,
 * when the peer is a trusted proxy (`HEIMDALL_TRUSTED_PROXIES`), the right-most `X-Forwarded-For` entry that is
 * not itself a trusted proxy. A value the client put into the header is therefore never taken unless every hop
 * to its right is a listed proxy (the proxy appends the address it saw). `null` without a socket.
 */
export function trustedClientAddress(event: H3Event | null | undefined): string | null {
  const req = event?.node?.req
  const peer = normalizePeerAddress(req?.socket?.remoteAddress)
  if (!peer || !ADDRESS_SHAPE.test(peer)) return null
  const proxies = parseAddressList(process.env.HEIMDALL_TRUSTED_PROXIES, { setting: 'HEIMDALL_TRUSTED_PROXIES' })
  const trusted = (address: string) => containsAddress(proxies, address.toLowerCase())
  if (!trusted(peer)) return peer
  const chain = forwardedChain(req?.headers?.['x-forwarded-for'])
  for (let i = chain.length - 1; i >= 0; i--) {
    const hop = normalizePeerAddress(chain[i])
    if (!trusted(hop)) return hop
  }
  return chain.length ? normalizePeerAddress(chain[0]) : peer
}
