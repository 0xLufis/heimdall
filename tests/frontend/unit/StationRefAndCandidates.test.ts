import { describe, it, expect } from 'vitest'
import { findStationByRef } from '../../../src/frontend/web/app/utils/deepLinkQueries'
import { candidatePickerItems, candidateSublabel } from '../../../src/frontend/web/app/utils/technicianCandidates'

describe('findStationByRef (ui-review A1)', () => {
  const stations = [
    { id: '3a9d5c1e-7b2f-4e8a-9c6d-0f1e2d3c4b5a', customIdentifier: 'NV-L1-OP030', name: 'Dispensing', pinnedObjectHandle: 'node-30' },
    { id: 'b0000000-0000-4000-8000-000000000002', customIdentifier: 'NV-L1-OP040', name: 'Dispensing' }
  ]

  it('matches by id, identifier and handle, ignoring case', () => {
    expect(findStationByRef(stations, '3A9D5C1E-7B2F-4E8A-9C6D-0F1E2D3C4B5A')?.customIdentifier).toBe('NV-L1-OP030')
    expect(findStationByRef(stations, 'nv-l1-op040')?.id).toBe('b0000000-0000-4000-8000-000000000002')
    expect(findStationByRef(stations, 'node-30')?.customIdentifier).toBe('NV-L1-OP030')
  })

  it('names no station for an ambiguous, unknown or empty reference', () => {
    expect(findStationByRef(stations, 'Dispensing')).toBeNull()
    expect(findStationByRef(stations, 'NV-L1')).toBeNull()
    expect(findStationByRef(stations, '  ')).toBeNull()
    expect(findStationByRef(null, 'NV-L1-OP030')).toBeNull()
  })
})

describe('technician candidate rows (ui-review B4)', () => {
  it('never prints "null", shows the role label and keeps the user id', () => {
    const items = candidatePickerItems([
      { id: 'demo-usr-ada', name: 'Ada Ampere (Demo)', email: 'ada@example.test', role: 'technician', department: null, specialization: null, isOutOfOffice: false },
      { id: 'demo-usr-eve', name: 'Eve', role: 'engineering_manager' },
      { name: 'No id' }
    ])
    expect(items).toHaveLength(2)
    expect(items[0]).toMatchObject({ id: 'demo-usr-ada', label: 'Ada Ampere (Demo)', sublabel: 'ada@example.test', badge: 'Maintenance Technician' })
    expect(items[1]!.sublabel).toBeUndefined()
    expect(items[1]!.badge).not.toContain('_')
    for (const item of items) expect(`${item.sublabel ?? ''} ${item.badge ?? ''}`).not.toMatch(/null|undefined/)
  })

  it('joins only the parts the server sent', () => {
    expect(candidateSublabel({ email: 'a@b.c', department: 'Assembly', specialization: '' })).toBe('a@b.c • Assembly')
    expect(candidatePickerItems('not a list')).toEqual([])
  })
})
