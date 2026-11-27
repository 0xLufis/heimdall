import type { NavItemKey, NavMenu, NavMenuItems } from '~/types/nav'
import type { MessageKey } from '~/locales'
import { RBAC_TOOLTIPS } from '~/composables/useRbacPermission'

/**
 * The sidebar, grouped by task: what is happening (Overview), the work (Maintenance), the things
 * worked on (Assets), their signals (Monitoring), how they are automated and configured, who may do
 * what (People & Access), and platform administration.
 *
 * Extension slots for later streams:
 * - group views (personnel groups, dedication views) belong in Maintenance next to Delegations,
 *   machine-group views in Assets next to Machine Groups;
 * - "Integrations" (external task trackers: Jira, generic REST trackers) sits in Automation &
 *   Configuration, the native "Task Board" in Maintenance next to Tickets.
 * Add an entry only once its page exists: `SidebarMenuStructure.test.ts` checks every link.
 *
 * Every section has a stable `id` (its collapse state is persisted under it), so headings can be
 * renamed without resetting what users collapsed.
 */
export const navMenu: NavMenu[] = [
  {
    id: 'overview',
    heading: 'Overview',
    items: [
      {
        key: 'dashboard',
        title: 'Dashboard',
        icon: 'i-lucide-layout-dashboard',
        link: '/dashboard'
      },
      {
        key: 'plantMap',
        title: 'Plant Map',
        icon: 'i-lucide-map',
        link: '/dashboard/map'
      }
    ]
  },
  {
    id: 'maintenance',
    heading: 'Maintenance',
    requiredModule: 'ticketing',
    items: [
      {
        key: 'tickets',
        title: 'Tickets',
        icon: 'i-lucide-wrench',
        link: '/dashboard/tickets',
        requiredModule: 'ticketing'
      },
      {
        key: 'escalations',
        title: 'Escalations',
        icon: 'i-lucide-siren',
        link: '/dashboard/escalations',
        requiredModule: 'ticketing'
      },
      {
        key: 'taskBoard',
        title: 'Task Board',
        icon: 'i-lucide-square-kanban',
        link: '/dashboard/tasks',
        requiredModule: 'ticketing'
      },
      {
        key: 'ticketTemplates',
        title: 'Ticket Templates',
        icon: 'i-lucide-file-stack',
        link: '/dashboard/tickets/templates',
        requiredModule: 'ticketing'
      },
      {
        key: 'delegations',
        title: 'Delegations',
        icon: 'i-lucide-calendar-clock',
        link: '/dashboard/delegations',
        requiredModule: 'ticketing'
      },
      {
        key: 'personnelGroups',
        title: 'Personnel Groups',
        icon: 'i-lucide-users',
        link: '/dashboard/personnel-groups',
        requiredModule: 'ticketing'
      },
      {
        key: 'dedications',
        title: 'Dedications',
        icon: 'i-lucide-grid-3x3',
        link: '/dashboard/dedications',
        requiredModule: 'ticketing'
      }
    ]
  },
  {
    id: 'assets',
    heading: 'Assets',
    items: [
      {
        key: 'machines',
        title: 'Machines',
        icon: 'i-lucide-cpu',
        link: '/dashboard/machines'
      },
      {
        key: 'machineGroups',
        title: 'Machine Groups',
        icon: 'i-lucide-folder-tree',
        link: '/dashboard/machine-groups'
      },
      {
        key: 'clientPcs',
        title: 'Client PCs',
        icon: 'i-lucide-monitor',
        link: '/dashboard/clients'
      },
      {
        key: 'inventory',
        title: 'Inventory',
        icon: 'i-lucide-package',
        link: '/dashboard/inventory',
        requiredModule: 'inventory'
      },
      {
        key: 'suppliers',
        title: 'Suppliers',
        icon: 'i-lucide-truck',
        link: '/dashboard/inventory/suppliers',
        requiredModule: 'inventory'
      }
    ]
  },
  {
    id: 'monitoring',
    heading: 'Monitoring',
    requiredModule: 'telemetry',
    items: [
      {
        key: 'telemetry',
        title: 'Telemetry',
        icon: 'i-lucide-activity',
        link: '/dashboard/telemetry',
        requiredModule: 'telemetry'
      },
      {
        key: 'fleetAnalytics',
        title: 'Fleet Analytics',
        icon: 'i-lucide-bar-chart-3',
        link: '/dashboard/analytics',
        requiredModule: 'telemetry'
      }
    ]
  },
  {
    id: 'automation',
    heading: 'Automation & Configuration',
    items: [
      {
        key: 'luaScripts',
        title: 'Lua Scripts',
        icon: 'i-lucide-code-2',
        link: '/dashboard/scripts',
        countKey: 'luaApprovals'
      },
      {
        key: 'templateStudio',
        title: 'Template Studio',
        icon: 'i-lucide-layout-template',
        link: '/dashboard/templates'
      },
      {
        key: 'agentPlugins',
        title: 'Agent Plugins',
        icon: 'i-lucide-plug-2',
        link: '/dashboard/plugins',
        requiredCapability: 'canManagePlugins',
        requiredTooltip: RBAC_TOOLTIPS.PLUGIN_MANAGEMENT
      },
      {
        key: 'integrations',
        title: 'Integrations',
        icon: 'i-lucide-plug',
        link: '/dashboard/integrations',
        requiredModule: 'ticketing'
      },
      {
        key: 'telemetryTemplates',
        title: 'Telemetry Templates',
        icon: 'i-lucide-file-code',
        link: '/dashboard/telemetry/templates',
        requiredCapability: 'canManageEndpoints',
        requiredTooltip: RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT,
        requiredModule: 'telemetry'
      },
      {
        key: 'telemetryConfig',
        title: 'Telemetry Config',
        icon: 'i-lucide-sliders',
        link: '/dashboard/telemetry/configure',
        requiredCapability: 'canManageEndpoints',
        requiredTooltip: RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT,
        requiredModule: 'telemetry'
      }
    ]
  },
  {
    id: 'people',
    heading: 'People & Access',
    items: [
      {
        key: 'users',
        title: 'Users',
        icon: 'i-lucide-users-round',
        link: '/dashboard/users',
        requiredCapability: 'canManageUsers',
        requiredTooltip: RBAC_TOOLTIPS.USER_MANAGEMENT
      },
      {
        key: 'organizations',
        title: 'Organizations',
        icon: 'i-lucide-building-2',
        link: '/dashboard/organizations',
        requiredCapability: 'canManageOrganizations',
        requiredTooltip: RBAC_TOOLTIPS.ORGANIZATION_MANAGEMENT
      },
      {
        key: 'securityGroups',
        title: 'Security Groups',
        icon: 'i-lucide-shield-check',
        link: '/dashboard/security-groups',
        requiredCapability: 'canManageActiveDirectory',
        requiredTooltip: RBAC_TOOLTIPS.IT_ADMIN
      }
    ]
  },
  {
    id: 'administration',
    heading: 'Administration',
    items: [
      {
        key: 'certificates',
        title: 'Certificates & Trust',
        icon: 'i-lucide-key-round',
        link: '/dashboard/admin/pki',
        requiredCapability: 'canManageActiveDirectory',
        requiredTooltip: RBAC_TOOLTIPS.IT_ADMIN
      },
      {
        key: 'systemSettings',
        title: 'System Settings',
        icon: 'i-lucide-sliders-horizontal',
        link: '/dashboard/admin/system-settings',
        requiredCapability: 'canAdministerSystem',
        requiredTooltip: RBAC_TOOLTIPS.SYSTEM_GOVERNANCE
      },
      {
        key: 'identityStudio',
        title: 'Identity Studio',
        icon: 'i-lucide-fingerprint',
        link: '/admin/studio',
        external: true,
        target: '_blank',
        requiredCapability: 'isSystemAdmin',
        requiredTooltip: RBAC_TOOLTIPS.SYSTEM_ADMIN,
        hideWhenUnauthorized: true
      }
    ]
  }
]

export const navMenuBottom: NavMenuItems = [
  {
    key: 'userSettings',
    title: 'User Settings',
    icon: 'i-lucide-settings',
    link: '/dashboard/settings'
  },
  {
    key: 'help',
    title: 'Help',
    icon: 'i-lucide-circle-help',
    link: '/dashboard/help'
  }
]

/** Translates a message key; the default keeps the English names (tests, code outside a component). */
export type NavTranslate = (key: MessageKey) => string

/** A sidebar entry's name in the current language (`translate` = `useAppI18n().t`), English without one. */
export function navItemTitle(item: { key?: NavItemKey; title: string }, translate?: NavTranslate): string {
  return item.key && translate ? translate(`nav.items.${item.key}`) : item.title
}

/** A sidebar section's heading in the current language (`nav.sections.<id>`), English without a translator. */
export function navSectionHeading(section: NavMenu, translate?: NavTranslate): string {
  return translate ? translate(`nav.sections.${section.id}` as MessageKey) : section.heading
}

/**
 * Every page's name by its link, from the sidebar above: the one definition the layout header builds the breadcrumb and
 * the browser tab title from, and that each page's heading repeats (`PageNames.test.ts` checks all three). With
 * `translate` the names are in the current language.
 */
export function navTitles(translate?: NavTranslate): Record<string, string> {
  const titles: Record<string, string> = {}
  for (const item of [...navMenu.flatMap(section => section.items), ...navMenuBottom]) {
    if ('link' in item && item.link) titles[item.link] = navItemTitle(item, translate)
  }
  return titles
}
