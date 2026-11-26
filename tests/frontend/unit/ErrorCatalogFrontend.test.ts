import { describe, it, expect } from 'vitest'
import { exportTwinCatDutXml } from '~/utils/errorTemplateEngine'
import type { ErrorTemplate } from '~/types/maintenance'

const tmpl = (errorCode: string, extra: Partial<ErrorTemplate> = {}): ErrorTemplate => ({
  id: errorCode, category: 'Error', errorGroup: 'G', errorCode, shortDescription: `${errorCode} short`, detailedDescription: '',
  targetKanbanState: 'Open', defaultTags: [], ...extra
})

// The DUT is what PLC programs compile against: its numbers must be the catalog's numeric codes (stable across
// exports), not list positions, and it names the catalog revision the PLC reports as `catalogVersion`.
describe('TwinCAT error enum export (versioned error catalog)', () => {
  it('uses the numeric code, then the sample FB error word, then a positional fallback', () => {
    const xml = exportTwinCatDutXml([
      tmpl('E-GRIP-01', { numericCode: 4012, sampleFbState: { blockName: 'FB', state: 'ERROR', errorCode: '16#9901' } }),
      tmpl('E-VAC-01', { sampleFbState: { blockName: 'FB', state: 'ERROR', errorCode: '16#9902' } }),
      tmpl('E-OTHER')
    ], 7)
    expect(xml).toContain('E_GRIP_01 := 4012,')
    expect(xml).toContain('E_VAC_01 := 16#9902,')
    expect(xml).toContain('E_OTHER := 1002 //')
    expect(xml).toContain("{attribute 'heimdall_catalog_revision' := '7'}")
  })

  // Review r10 D-5: template text must not become PLC declarations or XML.
  it('emits only integer literals, valid identifiers and comment text that cannot close the CDATA section', () => {
    const xml = exportTwinCatDutXml([
      tmpl('E-INJ-01', { sampleFbState: { blockName: 'FB', state: 'ERROR', errorCode: '1001,\n    E_SAFETY_OK := 0' } }),
      tmpl('E-INJ-02', { sampleFbState: { blockName: 'FB', state: 'ERROR', errorCode: '1) DINT;\nEND_TYPE' } }),
      tmpl('END_TYPE', { numericCode: 5, shortDescription: 'x]]></Declaration><Implementation>y\u2028z' }),
      tmpl('9-lives', { numericCode: 6 })
    ])
    expect(xml).not.toContain('E_SAFETY_OK')
    expect(xml).toContain('E_INJ_01 := 1000,')
    expect(xml).toContain('E_INJ_02 := 1001,')
    expect(xml).toContain('E_END_TYPE := 5,')
    expect(xml).toContain('E_9_lives := 6 //')
    expect(xml.match(/END_TYPE$/gm)).toHaveLength(1)
    const doc = new DOMParser().parseFromString(xml, 'application/xml')
    expect(doc.getElementsByTagName('parsererror')).toHaveLength(0)
    expect(doc.getElementsByTagName('Implementation')).toHaveLength(0)
    const declaration = doc.getElementsByTagName('Declaration')[0]!.textContent!
    const entries = declaration.split('\n').filter(line => /^\s+\w+ := /.test(line))
    expect(entries).toHaveLength(5)
  })

  it('omits the revision attribute when the catalog revision is unknown', () => {
    expect(exportTwinCatDutXml([tmpl('E-A', { numericCode: 1 })])).not.toContain('heimdall_catalog_revision')
  })
})

describe('TicketErrorDefinitionCard', () => {
  it('shows the resolved definition version, how it was resolved and what the controller reported', async () => {
    const { mount } = await import('@vue/test-utils')
    const { default: Card } = await import('~/components/tickets/TicketErrorDefinitionCard.vue')
    const wrapper = mount(Card, {
      props: {
        ticket: {
          alarmCode: '4012', reportedErrorNumber: 4012, reportedCatalogRevision: 1, errorResolution: 'CatalogRevision',
          errorDefinitionId: 'd-1', errorDefinitionVersion: 1, errorCatalogRevision: 1,
          errorDefinition: { definitionId: 'd-1', version: 1, errorCode: 'E_GRIPPER_TIMEOUT', numericCode: 4012, shortDescription: 'Gripper timeout' }
        }
      }
    })
    const text = wrapper.text()
    expect(text).toContain('Catalog revision')
    expect(text).toContain('E_GRIPPER_TIMEOUT')
    expect(text).toContain('#4012')
    expect(text).toContain('v1')
    expect(text).toContain('Gripper timeout')
  })

  it('marks an unresolved code and renders nothing without a resolution', async () => {
    const { mount } = await import('@vue/test-utils')
    const { default: Card } = await import('~/components/tickets/TicketErrorDefinitionCard.vue')
    expect(mount(Card, { props: { ticket: { alarmCode: 'ALM-X', errorResolution: 'Unresolved' } } }).text()).toContain('Unresolved')
    expect(mount(Card, { props: { ticket: { alarmCode: 'ALM-X' } } }).find('[data-testid="ticket-error-definition"]').exists()).toBe(false)
  })
})
