import { describe, it, expect } from 'vitest'
import { damewareLaunchUri, rdpProfile, remoteClientHost } from '~/utils/remoteClientHost'

// The .rdp file and the DameWare link are built from the agent-reported address only when it is a plain
// IP address or host name (review ui-05): an agent could report line breaks or URI syntax.
describe('native remote client address', () => {
  it('accepts IPv4, IPv6 and host names; IPv6 goes in brackets', () => {
    expect(remoteClientHost('10.42.2.11', 'IPC-L02')).toEqual({ address: '10.42.2.11', authority: '10.42.2.11' })
    expect(remoteClientHost(null, 'IPC-L02')).toEqual({ address: 'IPC-L02', authority: 'IPC-L02' })
    expect(remoteClientHost('', 'ipc-l02.plant.local')?.authority).toBe('ipc-l02.plant.local')
    expect(remoteClientHost('2001:db8::1', null)).toEqual({ address: '2001:db8::1', authority: '[2001:db8::1]' })
    expect(remoteClientHost('  10.42.2.11 ', null)?.address).toBe('10.42.2.11')
  })

  it.each([
    '10.1.2.3\ndrivestoredirect:s:*\nredirectclipboard:i:1\nfull address:s:rdp.attacker.example',
    '10.1.2.3\r\nx',
    '10.1.2.3:3389',
    'rdp.attacker.example?port=1',
    'host&use_cur_creds=1',
    'evil host',
    'a;b',
    'user@host',
    '10.1.2.300',
    '10.1',
    'fe80::1%eth0',
    '-leading-hyphen'
  ])('refuses %j (and does not fall back to the host name)', (reported) => {
    expect(remoteClientHost(reported, 'IPC-L02')).toBeNull()
  })

  it('builds nothing without a usable address', () => {
    const host = remoteClientHost('10.42.2.11', null)
    expect(damewareLaunchUri(host, 6129)).toBe('dwmrc://10.42.2.11?port=6129&use_cur_creds=1')
    expect(rdpProfile(host, 3389)!.split('\n')).toContain('full address:s:10.42.2.11:3389')
    expect(rdpProfile(remoteClientHost('2001:db8::1', null), 3389)!.split('\n')).toContain('full address:s:[2001:db8::1]:3389')
    expect(damewareLaunchUri(null, 6129)).toBeNull()
    expect(rdpProfile(null, 3389)).toBeNull()
  })
})
