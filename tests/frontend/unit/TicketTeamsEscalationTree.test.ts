import { describe, it, expect } from 'vitest'
import { parseQrUri, generateQrUri } from '~/utils/qrActionGenerator'
import { generateQrSvg } from '~/utils/qrSvgRenderer'
import { fromBackendGroup, toBackendGroup } from '~~/server/utils/machineGroupBackend'

describe('QR action payload hardening', () => {
  it('rejects unknown actions and invalid priorities from scanned payloads', () => {
    expect(parseQrUri('https://evil.example/mobile/action?action=delete-everything&stationId=X')).toBeNull()
    const parsed = parseQrUri('/mobile/action?action=report-incident&stationId=L06&prefillPriority=<script>')
    expect(parsed?.action).toBe('report-incident')
    expect(parsed?.prefillPriority).toBeUndefined()
  })

  it('ignores non-http(s) host overrides when generating URIs', () => {
    const uri = generateQrUri({ action: 'check-in', stationId: 'L06' }, 'javascript:alert(1)//')
    expect(uri.startsWith('javascript:')).toBe(false)
    expect(generateQrUri({ action: 'check-in' }, 'https://heimdall.plant/')).toBe('https://heimdall.plant/mobile/action?action=check-in')
  })

  it('never interpolates unsafe color strings into the generated SVG', () => {
    const svg = generateQrSvg('HELLO', { darkColor: '"/><script>alert(1)</script>', lightColor: '#fff' })
    expect(svg).not.toContain('<script>')
    expect(svg).toContain('fill="#000000"')
  })
})

describe('machine group BFF <-> backend mapping', () => {
  it('serialises arrays to JSON columns and strips server-managed fields', () => {
    const out = toBackendGroup({ id: 'x', createdAt: 'then', name: 'Line 1', machineIds: ['a'], machineTypes: ['AOI'] })
    expect(out).not.toHaveProperty('id')
    expect(out).not.toHaveProperty('createdAt')
    expect(out.machineIdsJson).toBe('["a"]')
    expect(out.machineTypesJson).toBe('["AOI"]')
  })

  it('forwards the owning organization for the backend to decide (only platform administrators may pick one)', () => {
    expect(toBackendGroup({ name: 'Line 1', organizationId: 'org-line-01' })).toMatchObject({ organizationId: 'org-line-01' })
    expect(toBackendGroup({ name: 'Fleet', organizationId: null })).toMatchObject({ organizationId: null })
    expect(toBackendGroup({ name: 'Line 1' })).not.toHaveProperty('organizationId')
    expect(fromBackendGroup({ name: 'g', organizationId: 'org-line-02', machineIdsJson: '[]' })).toMatchObject({ organizationId: 'org-line-02' })
  })

  it('parses JSON columns back into arrays and tolerates malformed JSON', () => {
    expect(fromBackendGroup({ name: 'g', machineIdsJson: '["m1"]', machineTypesJson: 'not-json' })).toMatchObject({
      machineIds: ['m1'],
      machineTypes: []
    })
  })
})
