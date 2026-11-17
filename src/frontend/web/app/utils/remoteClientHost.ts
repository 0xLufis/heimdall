/**
 * The address a native remote client (the downloadable .rdp file, the DameWare `dwmrc://` link) connects to:
 * the controller's agent-reported IP address, else its host name. Both come from the agent's system report
 * unchecked, so a value with line breaks or URI syntax would inject settings into the .rdp file
 * (`drivestoredirect`, another `full address`, ...) or redirect the link (and the administrator's current
 * Windows credentials, `use_cur_creds=1`) to another host. Only a plain IPv4 / IPv6 literal or a DNS / NetBIOS
 * host name is used; anything else gives null and nothing is built from it.
 */

const IPV4 = /^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/
const IPV6_CHARS = /^[0-9a-f:.]+$/i
const HOST_LABEL = /^[A-Za-z0-9_]([A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?$/

function isIpv6(value: string): boolean {
  if (!value.includes(':') || !IPV6_CHARS.test(value)) return false
  try {
    return new URL(`http://[${value}]/`).hostname.length > 2
  } catch {
    return false
  }
}

function isHostName(value: string): boolean {
  if (value.length > 253) return false
  const labels = value.split('.')
  // All-numeric dotted names are IPv4 shorthands to some parsers ("10.1"), not host names.
  if (labels.every(l => /^\d+$/.test(l))) return false
  return labels.every(l => HOST_LABEL.test(l))
}

export interface RemoteClientHost {
  /** The address as reported (IPv6 without brackets). */
  address: string
  /** Its form inside a URI authority or an .rdp `full address` (IPv6 in brackets). */
  authority: string
}

/** The controller's IP address (else host name) when it is a plain address or host name; null otherwise. */
export function remoteClientHost(ipAddress: string | null | undefined, hostname: string | null | undefined): RemoteClientHost | null {
  // The value that would be used, as reported: one that does not pass is refused, not replaced by the other.
  const value = (ipAddress || hostname || '').trim()
  if (!value) return null
  if (IPV4.test(value) || isHostName(value)) return { address: value, authority: value }
  if (isIpv6(value)) return { address: value, authority: `[${value}]` }
  return null
}

/** The DameWare Mini Remote Control deep link, or null without a usable address. */
export function damewareLaunchUri(host: RemoteClientHost | null, port: number): string | null {
  return host ? `dwmrc://${host.authority}?port=${port}&use_cur_creds=1` : null
}

/** The .rdp profile, or null without a usable address. */
export function rdpProfile(host: RemoteClientHost | null, port: number): string | null {
  if (!host) return null
  return [
    'screen mode id:i:2',
    'use multimon:i:0',
    'desktopwidth:i:1920',
    'desktopheight:i:1080',
    'session bpp:i:32',
    'winposstr:s:0,1,0,0,800,600',
    `full address:s:${host.authority}:${port}`,
    'prompt for credentials:i:1',
    'negotiate security layer:i:1'
  ].join('\n')
}
