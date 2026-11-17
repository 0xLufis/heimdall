// @vitest-environment node
import { describe, it, expect, vi } from 'vitest'
import { containsAddress, namesAddress, parseAddressList, parseIpv4Cidr } from '~~/server/utils/addressList'

// Strict parsing of address lists from configuration (HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS, HEIMDALL_TRUSTED_PROXIES).
describe('address lists from configuration', () => {
  it('accepts an IPv4 prefix only as 1 to 3 digits up to 32', () => {
    expect(parseIpv4Cidr('10.20.0.0/16')).toEqual({ base: '10.20.0.0', prefix: 16 })
    expect(parseIpv4Cidr('0.0.0.0/0')).toEqual({ base: '0.0.0.0', prefix: 0 })
    expect(parseIpv4Cidr('10.20.0.0/032')).toEqual({ base: '10.20.0.0', prefix: 32 })
    for (const bad of ['10.20.0.0/', '10.20.0.0/0x10', '10.20.0.0/1e1', '10.20.0.0/33', '10.20.0.0/ 16', '10.20.0.0/16/8', '10.20.0/16', 'fd00::/8', '/16']) {
      expect(parseIpv4Cidr(bad), bad).toBeNull()
    }
  })

  it('ignores malformed entries and warns once per entry', () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    const raw = '10.30.0.0/, 10.31.0.0/24, 10.31.9.9, gw.plant.local, not a host'
    const list = parseAddressList(raw, { setting: 'TEST_LIST', hostNames: true })
    parseAddressList(raw, { setting: 'TEST_LIST', hostNames: true })
    expect(list.size).toBe(3)
    expect([...list.hostNames]).toEqual(['gw.plant.local'])
    expect(containsAddress(list, '10.31.0.200')).toBe(true)
    expect(containsAddress(list, '8.8.8.8')).toBe(false)
    expect(namesAddress(list, '10.31.9.9')).toBe(true)
    expect(namesAddress(list, '10.31.0.200')).toBe(false)
    expect(warn).toHaveBeenCalledTimes(2)
    // Without host names allowed, a name is malformed too.
    expect(parseAddressList('gw.plant.local', { setting: 'TEST_LIST_IPS' }).size).toBe(0)
  })

  it('matches IPv4-mapped IPv6 and any IPv6 spelling, and a /32 names its address', () => {
    const list = parseAddressList('10.0.5.0/24, 2001:DB8:0:0::1, 192.0.2.7/32', { setting: 'TEST_LIST_MAPPED' })
    expect(containsAddress(list, '::ffff:10.0.5.77')).toBe(true)
    expect(containsAddress(list, '2001:db8::1')).toBe(true)
    expect(namesAddress(list, '192.0.2.7')).toBe(true)
    expect(containsAddress(list, 'not-an-address')).toBe(false)
  })
})
