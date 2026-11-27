import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { useAppI18n, SUPPORTED_LOCALES, translate, hasMessage } from '~/composables/useAppI18n'
import { useFeatureFlags, getAppFeatureFlags } from '~/composables/useFeatureFlags'
import fs from 'node:fs'
import path from 'node:path'
import { PLATFORM_MODULE_MANIFESTS } from '~/types/modules'
import { assertModuleEnabled, getFeatureFlags } from '~~/server/utils/featureFlags'
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'
import ModularFeaturesManager from '~/components/admin/ModularFeaturesManager.vue'
import { navMenu } from '~/constants/menus'

describe('Modular Features Architecture & Frontend i18n Suite', () => {
  const originalEnv = { ...process.env }
  const storageMock = new Map<string, string>()

  beforeEach(() => {
    process.env = { ...originalEnv }
    storageMock.clear()
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => storageMock.get(key) || null,
      setItem: (key: string, value: string) => storageMock.set(key, value),
      removeItem: (key: string) => storageMock.delete(key),
      clear: () => storageMock.clear()
    })
  })

  afterEach(() => {
    process.env = { ...originalEnv }
    vi.unstubAllGlobals()
  })

  describe('Internationalization Composable (useAppI18n)', () => {
    it('initializes with English by default and translates standard keys', () => {
      const { locale, t } = useAppI18n()
      expect(locale.value).toBe('en')
      expect(t('common.actions.save')).toBe('Save')
      expect(t('common.words.status')).toBe('Status')
      expect(t('nav.items.dashboard')).toBe('Dashboard')
      expect(t('nav.items.tickets')).toBe('Tickets')
    })

    it('switches locale to Hungarian and back', () => {
      const { locale, setLocale, t } = useAppI18n()
      setLocale('hu')
      expect(locale.value).toBe('hu')
      expect(t('common.actions.save')).toBe('Mentés')
      expect(t('common.actions.cancel')).toBe('Mégse')
      expect(t('nav.items.tickets')).toBe('Hibajegyek')
      expect(t('nav.items.inventory')).toBe('Készlet')
      expect(storageMock.get('heimdall_locale')).toBe('hu')

      setLocale('en')
      expect(locale.value).toBe('en')
      expect(t('common.actions.save')).toBe('Save')
    })

    it('interpolates named parameters and picks plural forms per language', () => {
      expect(translate('en', 'common.time.minutesAgo', { count: 5 })).toBe('5 min ago')
      expect(translate('hu', 'common.time.minutesAgo', { count: 5 })).toBe('5 perce')
      expect(translate('en', 'common.state.resultCount', { count: 1 })).toBe('1 result')
      expect(translate('en', 'common.state.resultCount', { count: 3 })).toBe('3 results')
      // Hungarian: no plural after a numeral, one form for every count.
      expect(translate('hu', 'common.state.resultCount', { count: 1 })).toBe('1 találat')
      expect(translate('hu', 'common.state.resultCount', { count: 3 })).toBe('3 találat')
      // A parameter that is not passed stays visible instead of disappearing.
      expect(translate('en', 'common.time.minutesAgo')).toBe('{count} min ago')
    })

    it('falls back to English for a key Hungarian lacks, and to the key when English lacks it too', () => {
      expect(translate('hu', 'nonexistent.path.key')).toBe('nonexistent.path.key')
      expect(hasMessage('common.actions.save')).toBe(true)
      expect(hasMessage('nonexistent.path.key')).toBe(false)
    })

    it('labels enum values through messages and falls back to the generic enum label', () => {
      const { tEnum } = useAppI18n()
      expect(tEnum('nav.items', 'tickets')).toBe('Tickets')
      expect(tEnum('tickets.status', 'SomethingNew')).toBe('Something new')
      expect(tEnum('tickets.status', '')).toBe('—')
    })

    it('formats currencies and numbers in the current language', () => {
      const { setLocale, formatCurrency, formatNumber } = useAppI18n()
      setLocale('hu')
      expect(formatCurrency(250000, 'HUF')).toContain('Ft')
      const huEur = formatCurrency(1250.5, 'EUR')
      expect(huEur.includes('€') || huEur.includes('EUR')).toBe(true)
      expect(formatNumber(1250.5, 2)).toMatch(/1\s?250,5/)
      setLocale('en')
      expect(formatCurrency(1250.5, 'EUR')).toContain('€')
      expect(formatNumber(1250.5, 2)).toBe('1,250.5')
    })

    it('lists supported locales correctly', () => {
      expect(SUPPORTED_LOCALES).toHaveLength(2)
      expect(SUPPORTED_LOCALES.map(l => l.code)).toEqual(['en', 'hu'])
    })
  })

  describe('Modular Feature Architecture & Flags (useFeatureFlags)', () => {
    it('has all four core platform module manifests defined', () => {
      expect(PLATFORM_MODULE_MANIFESTS.core).toBeDefined()
      expect(PLATFORM_MODULE_MANIFESTS.core.isRequired).toBe(true)
      expect(PLATFORM_MODULE_MANIFESTS.ticketing).toBeDefined()
      expect(PLATFORM_MODULE_MANIFESTS.inventory).toBeDefined()
      expect(PLATFORM_MODULE_MANIFESTS.telemetry).toBeDefined()

      // Dependencies check: addons depend on Core
      expect(PLATFORM_MODULE_MANIFESTS.ticketing.dependencies).toContain('core')
      expect(PLATFORM_MODULE_MANIFESTS.inventory.dependencies).toContain('core')
      expect(PLATFORM_MODULE_MANIFESTS.telemetry.dependencies).toContain('core')
    })

    it('enables all modules by default in full monolith configuration', () => {
      const { enableTicketing, enableInventory, enableTelemetry, isMinimalMode, isModuleEnabled } = useFeatureFlags()
      expect(enableTicketing.value).toBe(true)
      expect(enableInventory.value).toBe(true)
      expect(enableTelemetry.value).toBe(true)
      expect(isMinimalMode.value).toBe(false)
      expect(isModuleEnabled('core')).toBe(true)
      expect(isModuleEnabled('ticketing')).toBe(true)
      expect(isModuleEnabled('inventory')).toBe(true)
      expect(isModuleEnabled('telemetry')).toBe(true)
    })

    it('dynamically toggles modules on the client and flags minimal mode', () => {
      const { setModuleEnabled, isModuleEnabled, isMinimalMode, resetModulesToDefault } = useFeatureFlags()

      // Disabling inventory activates minimal mode
      setModuleEnabled('inventory', false)
      expect(isModuleEnabled('inventory')).toBe(false)
      expect(isMinimalMode.value).toBe(true)

      // Core cannot be disabled
      setModuleEnabled('core', false)
      expect(isModuleEnabled('core')).toBe(true)

      // Re-enabling inventory restores monolith mode
      setModuleEnabled('inventory', true)
      expect(isModuleEnabled('inventory')).toBe(true)
      expect(isMinimalMode.value).toBe(false)

      resetModulesToDefault()
    })

    it('persists client module overrides across reloads via localStorage', () => {
      const { setModuleEnabled } = useFeatureFlags()
      setModuleEnabled('telemetry', false)

      const stored = storageMock.get('heimdall_modules_config')
      expect(stored).toBeDefined()
      expect(JSON.parse(stored!)).toEqual({ telemetry: false })

      const { resetModulesToDefault, isModuleEnabled } = useFeatureFlags()
      resetModulesToDefault()
      expect(storageMock.has('heimdall_modules_config')).toBe(false)
    })
  })

  describe('Server Feature Flags & Module Gating (featureFlags.ts)', () => {
    it('evaluates server module flags as enabled by default', () => {
      delete process.env.HEIMDALL_MODULE_TICKETING
      delete process.env.HEIMDALL_MODULE_INVENTORY
      delete process.env.HEIMDALL_MODULE_TELEMETRY

      const flags = getFeatureFlags()
      expect(flags.enableTicketing).toBe(true)
      expect(flags.enableInventory).toBe(true)
      expect(flags.enableTelemetry).toBe(true)
    })

    it('assertModuleEnabled does not throw for core module regardless of env', () => {
      expect(() => assertModuleEnabled('core')).not.toThrow()
    })

    it('assertModuleEnabled throws 503 when a module is disabled via environment variable', () => {
      process.env.HEIMDALL_MODULE_TICKETING = 'false'
      expect(() => assertModuleEnabled('ticketing')).toThrowError(/Service Unavailable: Module 'ticketing' is currently disabled/)

      process.env.HEIMDALL_MODULE_INVENTORY = 'false'
      expect(() => assertModuleEnabled('inventory')).toThrowError(/Service Unavailable: Module 'inventory' is currently disabled/)

      process.env.HEIMDALL_MODULE_TELEMETRY = 'false'
      expect(() => assertModuleEnabled('telemetry')).toThrowError(/Service Unavailable: Module 'telemetry' is currently disabled/)
    })

    it('handles case-insensitive and industrial truthy/falsy values for module flags', () => {
      process.env.HEIMDALL_MODULE_TICKETING = '0'
      process.env.HEIMDALL_MODULE_INVENTORY = 'off'
      process.env.HEIMDALL_MODULE_TELEMETRY = 'disabled'

      const flags = getFeatureFlags()
      expect(flags.enableTicketing).toBe(false)
      expect(flags.enableInventory).toBe(false)
      expect(flags.enableTelemetry).toBe(false)

      process.env.HEIMDALL_MODULE_TICKETING = '1'
      process.env.HEIMDALL_MODULE_INVENTORY = 'yes'
      process.env.HEIMDALL_MODULE_TELEMETRY = 'on'

      const flagsOn = getFeatureFlags()
      expect(flagsOn.enableTicketing).toBe(true)
      expect(flagsOn.enableInventory).toBe(true)
      expect(flagsOn.enableTelemetry).toBe(true)
    })

    it('supports alternative environment variable names for modules', () => {
      process.env.HEIMDALL_ENABLE_TICKETING = 'false'
      process.env.ENABLE_INVENTORY = '0'
      process.env.ENABLE_TELEMETRY = 'no'

      const flags = getFeatureFlags()
      expect(flags.enableTicketing).toBe(false)
      expect(flags.enableInventory).toBe(false)
      expect(flags.enableTelemetry).toBe(false)
    })

    it('supports deployment presets via HEIMDALL_MODULE_PRESET', () => {
      process.env.HEIMDALL_MODULE_PRESET = 'telemetry-ticketing'
      const ttFlags = getFeatureFlags()
      expect(ttFlags.enableTicketing).toBe(true)
      expect(ttFlags.enableInventory).toBe(false)
      expect(ttFlags.enableTelemetry).toBe(true)

      process.env.HEIMDALL_MODULE_PRESET = 'ticketing-only'
      const toFlags = getFeatureFlags()
      expect(toFlags.enableTicketing).toBe(true)
      expect(toFlags.enableInventory).toBe(false)
      expect(toFlags.enableTelemetry).toBe(false)

      process.env.HEIMDALL_MODULE_PRESET = 'core-only'
      const coFlags = getFeatureFlags()
      expect(coFlags.enableTicketing).toBe(false)
      expect(coFlags.enableInventory).toBe(false)
      expect(coFlags.enableTelemetry).toBe(false)
    })

    it('supports HEIMDALL_MODULES inclusion list and HEIMDALL_DISABLED_MODULES exclusion list', () => {
      process.env.HEIMDALL_MODULES = 'core,ticketing'
      const incFlags = getFeatureFlags()
      expect(incFlags.enableTicketing).toBe(true)
      expect(incFlags.enableInventory).toBe(false)
      expect(incFlags.enableTelemetry).toBe(false)

      delete process.env.HEIMDALL_MODULES
      process.env.HEIMDALL_DISABLED_MODULES = 'inventory,telemetry'
      const excFlags = getFeatureFlags()
      expect(excFlags.enableTicketing).toBe(true)
      expect(excFlags.enableInventory).toBe(false)
      expect(excFlags.enableTelemetry).toBe(false)
    })

    it('gives explicit individual variables precedence over presets and lists', () => {
      process.env.HEIMDALL_MODULE_PRESET = 'core-only'
      process.env.HEIMDALL_MODULE_TELEMETRY = 'true'
      const flags = getFeatureFlags()
      expect(flags.enableTicketing).toBe(false)
      expect(flags.enableInventory).toBe(false)
      expect(flags.enableTelemetry).toBe(true)
    })
  })

  describe('Navigation Menu Module Tagging', () => {
    it('tags appropriate menu items and groups with requiredModule', () => {
      // Find Inventory item
      const assetsGroup = navMenu.find(g => g.heading === 'Assets')
      expect(assetsGroup).toBeDefined()
      const invItem = assetsGroup?.items.find((i: any) => i.title === 'Inventory') as any
      expect(invItem).toBeDefined()
      expect(invItem.requiredModule).toBe('inventory')

      // Find Monitoring group
      const dataGroup = navMenu.find(g => g.heading === 'Monitoring')
      expect(dataGroup).toBeDefined()
      expect(dataGroup?.requiredModule).toBe('telemetry')
      for (const item of (dataGroup?.items || []) as any[]) {
        expect(item.requiredModule).toBe('telemetry')
      }

      // Find Maintenance group
      const maintGroup = navMenu.find(g => g.heading === 'Maintenance')
      expect(maintGroup).toBeDefined()
      expect(maintGroup?.requiredModule).toBe('ticketing')
      for (const item of (maintGroup?.items || []) as any[]) {
        expect(item.requiredModule).toBe('ticketing')
      }
    })
  })

  describe('UI Component Verification', () => {
    it('mounts LanguageSwitcher component and switches locales via inline variant', async () => {
      const wrapper = mount(LanguageSwitcher, {
        props: {
          variant: 'inline'
        }
      })

      expect(wrapper.exists()).toBe(true)
      const huButton = wrapper.find('[data-testid="locale-btn-hu"]')
      expect(huButton.exists()).toBe(true)

      await huButton.trigger('click')
      const { locale } = useAppI18n()
      expect(locale.value).toBe('hu')

      const enButton = wrapper.find('[data-testid="locale-btn-en"]')
      await enButton.trigger('click')
      expect(locale.value).toBe('en')
    })

    it('mounts ModularFeaturesManager component and renders module cards and presets', async () => {
      const wrapper = mount(ModularFeaturesManager)
      expect(wrapper.exists()).toBe(true)

      // Should render preset buttons
      expect(wrapper.text()).toContain('Quick Deployment Presets')
      expect(wrapper.text()).toContain('Standard Full Monolith')
      expect(wrapper.text()).toContain('Telemetry + Ticketing (No Inventory)')

      // Should render module cards
      expect(wrapper.text()).toContain('Core Platform')
      expect(wrapper.text()).toContain('Maintenance Ticketing')
      expect(wrapper.text()).toContain('Inventory & Spare Parts')
      expect(wrapper.text()).toContain('Industrial Telemetry')

      // Test toggling inventory module
      const invToggle = wrapper.find('[data-testid="toggle-inventory"]')
      expect(invToggle.exists()).toBe(true)
      await invToggle.trigger('click')

      const notification = wrapper.find('[data-testid="module-notification"]')
      expect(notification.exists()).toBe(true)

      const { isMinimalMode, resetModulesToDefault } = useFeatureFlags()
      expect(isMinimalMode.value).toBe(true)

      resetModulesToDefault()
    })
  })

  describe('No invented plugin catalogue (review ui-10)', () => {
    // usePlugins was a hard-coded, browser-local list of "plugins" (a Beckhoff TwinCAT hub, an SAP PM connector, ...)
    // whose switches wrote only this browser's localStorage and changed nothing. Agent plugins live on /dashboard/plugins.
    it('the modules tab lists no plugins and has no plugin switches, and points to the agent plugins page', () => {
      const wrapper = mount(ModularFeaturesManager, { global: { stubs: { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } } } })
      for (const invented of ['Beckhoff TwinCAT Automation Hub', 'SAP Plant Maintenance', 'Plugin System & Dynamic Feature Addons']) {
        expect(wrapper.text()).not.toContain(invented)
      }
      expect(wrapper.text()).not.toMatch(/\d+ \/ \d+ Active/)
      expect(wrapper.find('[data-testid="plugin-registry-card"]').exists()).toBe(false)
      expect(wrapper.findAll('[data-testid^="toggle-plugin-"]')).toHaveLength(0)
      expect(wrapper.get('[data-testid="agent-plugins-note"] a').attributes('href')).toBe('/dashboard/plugins')
      expect(storageMock.has('heimdall_plugins_registry')).toBe(false)
    })

    it('has no browser-local plugin registry left in the app', () => {
      const web = path.resolve(__dirname, '../../../src/frontend/web/app')
      expect(fs.existsSync(path.join(web, 'composables/usePlugins.ts'))).toBe(false)
      const sources: string[] = []
      const walk = (dir: string) => {
        for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
          const full = path.join(dir, entry.name)
          if (entry.isDirectory()) walk(full)
          else if (/\.(ts|vue)$/.test(entry.name)) sources.push(full)
        }
      }
      walk(web)
      expect(sources.filter(f => /heimdall_plugins_registry|usePlugins\(/.test(fs.readFileSync(f, 'utf-8')))).toEqual([])
    })
  })

  describe('Language Hot-Swap & Event Synchronization', () => {
    it('dispatches custom locale-changed event and updates DOM document language', () => {
      const { setLocale, locale } = useAppI18n()
      let eventDispatched = false
      let dispatchedLocale = ''

      const listener = (event: any) => {
        eventDispatched = true
        dispatchedLocale = event.detail?.locale
      }

      window.addEventListener('heimdall:locale-changed', listener)

      setLocale('hu')
      expect(locale.value).toBe('hu')
      expect(eventDispatched).toBe(true)
      expect(dispatchedLocale).toBe('hu')
      expect(document.documentElement.lang).toBe('hu')

      setLocale('en')
      expect(locale.value).toBe('en')
      expect(dispatchedLocale).toBe('en')
      expect(document.documentElement.lang).toBe('en')

      window.removeEventListener('heimdall:locale-changed', listener)
    })
  })
})

