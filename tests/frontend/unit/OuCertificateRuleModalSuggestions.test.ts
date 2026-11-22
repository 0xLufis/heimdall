import { afterEach, describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import OuCertificateRuleModal from '~/components/admin/OuCertificateRuleModal.vue'

// The OU suggestions come from the directory (/api/activedirectory/ous) only. The modal used to
// start with five invented factory OUs and keep them when the directory had none or failed.
const flush = () => new Promise(resolve => setTimeout(resolve, 0))
const slot = { template: '<div><slot /></div>' }
const global = { stubs: { Dialog: slot, DialogContent: slot, DialogHeader: slot, DialogTitle: slot, DialogDescription: slot, DialogFooter: slot } }

afterEach(() => vi.unstubAllGlobals())

describe('OuCertificateRuleModal OU suggestions', () => {
  it('suggests nothing when the directory cannot be read', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => { throw new Error('502') }))
    const wrapper = mount(OuCertificateRuleModal, { props: { open: true }, global })
    await flush()
    expect(wrapper.text()).toContain('Active Directory OU Path')
    expect(wrapper.find('[data-testid="ou-suggestions"]').exists()).toBe(false)
    expect(wrapper.html()).not.toContain('Milling (VLAN30-Machining)')
  })

  it('suggests the directory OUs only', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => [{ ouPath: 'OU=Press,OU=Hall2,DC=plant,DC=example' }]))
    const wrapper = mount(OuCertificateRuleModal, { props: { open: true }, global })
    await flush()
    const suggestions = wrapper.find('[data-testid="ou-suggestions"]')
    expect(suggestions.exists()).toBe(true)
    expect(suggestions.findAll('button')).toHaveLength(1)
    expect(suggestions.text()).toContain('Press (Hall2)')
  })
})
