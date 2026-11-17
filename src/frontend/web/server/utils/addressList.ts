import { BlockList, isIP } from 'node:net'

/**
 * Address lists read from configuration (`HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS`, `HEIMDALL_TRUSTED_PROXIES`):
 * comma-separated entries, each an IP address, an IPv4 CIDR `a.b.c.d/n` or, where the setting allows it,
 * a host name. Parsing is strict: a prefix is 1 to 3 digits and at most 32, so "10.20.0.0/", "10.0.0.0/0x10",
 * "10.0.0.0/1e1" or "10.0.0.0/33" are malformed. A malformed entry is ignored (and logged once): it never
 * widens the list. (`Number('')` is 0, so "10.20.0.0/" used to read as /0 and match every address.)
 */
export interface AddressList {
  /** IP address entries and IPv4 `/32` entries: the addresses named exactly. */
  addresses: BlockList
  /** IPv4 CIDR entries. */
  networks: BlockList
  /** Host name entries, lower case (only where the setting allows names). */
  hostNames: Set<string>
  /** Number of usable entries. */
  size: number
}

const PREFIX = /^\d{1,3}$/
const HOST_NAME = /^[a-z0-9]([a-z0-9-]{0,62})(\.[a-z0-9]([a-z0-9-]{0,62}))*$/

const warned = new Set<string>()

function warnOnce(setting: string, entry: string, problem: string): void {
  const key = `${setting}\u0000${entry}`
  if (warned.has(key)) return
  warned.add(key)
  console.warn(`[config] ${setting}: ${problem} "${entry}"`)
}

/** `a.b.c.d/n` with a decimal prefix 0..32, else null. */
export function parseIpv4Cidr(entry: string): { base: string; prefix: number } | null {
  const slash = entry.indexOf('/')
  if (slash < 0) return null
  const base = entry.slice(0, slash)
  const bits = entry.slice(slash + 1)
  if (isIP(base) !== 4 || !PREFIX.test(bits)) return null
  const prefix = Number(bits)
  return prefix <= 32 ? { base, prefix } : null
}

function ipType(address: string): 'ipv4' | 'ipv6' {
  return isIP(address) === 6 ? 'ipv6' : 'ipv4'
}

export function parseAddressList(raw: string | undefined | null, options: { setting: string; hostNames?: boolean }): AddressList {
  const list: AddressList = { addresses: new BlockList(), networks: new BlockList(), hostNames: new Set(), size: 0 }
  for (const entry of (raw || '').split(',').map(e => e.trim().toLowerCase()).filter(Boolean)) {
    if (entry.includes('/')) {
      const cidr = parseIpv4Cidr(entry)
      if (!cidr) {
        warnOnce(options.setting, entry, 'ignoring the malformed entry (an IPv4 CIDR needs a prefix of 0 to 32)')
        continue
      }
      if (cidr.prefix === 0) warnOnce(options.setting, entry, 'the entry matches every IPv4 address')
      list.networks.addSubnet(cidr.base, cidr.prefix, 'ipv4')
      if (cidr.prefix === 32) list.addresses.addAddress(cidr.base, 'ipv4')
    } else if (isIP(entry) !== 0) {
      list.addresses.addAddress(entry, ipType(entry))
    } else if (options.hostNames && entry.length <= 253 && HOST_NAME.test(entry)) {
      list.hostNames.add(entry)
    } else {
      warnOnce(options.setting, entry, options.hostNames
        ? 'ignoring the malformed entry (not an IP address, IPv4 CIDR or host name)'
        : 'ignoring the malformed entry (not an IP address or IPv4 CIDR)')
      continue
    }
    list.size++
  }
  return list
}

/** `BlockList.check` that answers false (no match) for anything it cannot check. */
function blocks(set: BlockList, address: string): boolean {
  if (isIP(address) === 0) return false
  try {
    return set.check(address, ipType(address))
  } catch {
    return false
  }
}

/** True when `address` (an IP address) is one the list names exactly (an address entry or IPv4 `/32`). */
export function namesAddress(list: AddressList, address: string): boolean {
  return blocks(list.addresses, address)
}

/** True when `address` (an IP address) is named exactly or lies in one of the list's networks (IPv4-mapped IPv6 included). */
export function containsAddress(list: AddressList, address: string): boolean {
  return blocks(list.addresses, address) || blocks(list.networks, address)
}
