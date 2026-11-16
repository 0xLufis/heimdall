import { describe, it, expect } from 'vitest'
import { buildEntityLink, controllerPath, machinePath, resolveEntityKind } from '~/utils/entityLinks'

describe('entity deep links', () => {
  it('deep-links each entity kind to the page that opens that entity', () => {
    expect(buildEntityLink('machine', 'm-1', 'OP20 Weld')).toBe('/dashboard/machines/m-1')
    expect(buildEntityLink('controller', 'c-1', 'IPC-L1-02')).toBe('/dashboard/clients/c-1')
    expect(buildEntityLink('ticket', 't-9')).toBe('/dashboard/tickets/t-9')
    expect(buildEntityLink('user', 'u 1')).toBe('/dashboard/users/u%201')
    expect(buildEntityLink('inventory', 'p-7')).toBe('/dashboard/inventory/p-7')
  })

  it('links by name when the id is missing: a station search, a controller by hostname', () => {
    expect(buildEntityLink('machine', null, 'OP20 Weld')).toBe('/dashboard/machines?search=OP20+Weld')
    expect(buildEntityLink('machine', 'machine-unknown', '')).toBe('/dashboard/machines')
    expect(buildEntityLink('controller', '', 'IPC-L1-02')).toBe('/dashboard/clients/IPC-L1-02')
    expect(buildEntityLink('controller', '', '')).toBe('/dashboard/clients')
  })

  it('names a tab of the entity page in the query, the default tab by the bare path', () => {
    expect(machinePath('m 1')).toBe('/dashboard/machines/m%201')
    expect(machinePath('m-1', 'overview')).toBe('/dashboard/machines/m-1')
    expect(machinePath('m-1', 'hardware')).toBe('/dashboard/machines/m-1?tab=hardware')
    expect(controllerPath('c-1', 'agent')).toBe('/dashboard/clients/c-1?tab=agent')
  })

  it('falls back to the list page for placeholder ids', () => {
    expect(buildEntityLink('inventory', 'asset-unknown')).toBe('/dashboard/inventory')
    expect(buildEntityLink('ticket', undefined)).toBe('/dashboard/tickets')
  })

  it('resolves the kind from item type first, then source table', () => {
    expect(resolveEntityKind({ itemType: 'ClientPc' })).toBe('controller')
    expect(resolveEntityKind({ itemType: 'Machine', sourceTable: 'inventory' })).toBe('machine')
    expect(resolveEntityKind({ itemType: 'hardware', sourceTable: 'inventory' })).toBe('inventory')
    expect(resolveEntityKind({ itemType: 'whatever', sourceTable: 'tickets' })).toBe('ticket')
  })
})
