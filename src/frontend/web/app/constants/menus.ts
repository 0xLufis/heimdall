import type { NavMenu, NavMenuItems } from '~/types/nav'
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
        title: 'Dashboard',
        icon: 'i-lucide-layout-dashboard',
        link: '/dashboard'
      },
      {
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
        title: 'Tickets',
        icon: 'i-lucide-wrench',
        link: '/dashboard/tickets',
        requiredModule: 'ticketing'
      },
      {
        title: 'Escalations',
        icon: 'i-lucide-siren',
        link: '/dashboard/escalations',
        requiredModule: 'ticketing'
      },
      {
        title: 'Task Board',
        icon: 'i-lucide-square-kanban',
        link: '/dashboard/tasks',
        requiredModule: 'ticketing'
      },
      {
        title: 'Ticket Templates',
        icon: 'i-lucide-file-stack',
        link: '/dashboard/tickets/templates',
        requiredModule: 'ticketing'
      },
      {
        title: 'Delegations',
        icon: 'i-lucide-calendar-clock',
        link: '/dashboard/delegations',
        requiredModule: 'ticketing'
      },
      {
        title: 'Personnel Groups',
        icon: 'i-lucide-users',
        link: '/dashboard/personnel-groups',
        requiredModule: 'ticketing'
      },
      {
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
        title: 'Machines',
        icon: 'i-lucide-cpu',
        link: '/dashboard/machines'
      },
      {
        title: 'Machine Groups',
        icon: 'i-lucide-folder-tree',
        link: '/dashboard/machine-groups'
      },
      {
        title: 'Client PCs',
        icon: 'i-lucide-monitor',
        link: '/dashboard/clients'
      },
      {
        title: 'Inventory',
        icon: 'i-lucide-package',
        link: '/dashboard/inventory',
        requiredModule: 'inventory'
      },
      {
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
        title: 'Telemetry',
        icon: 'i-lucide-activity',
        link: '/dashboard/telemetry',
        requiredModule: 'telemetry'
      },
      {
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
        title: 'Lua Scripts',
        icon: 'i-lucide-code-2',
        link: '/dashboard/scripts',
        countKey: 'luaApprovals'
      },
      {
        title: 'Template Studio',
        icon: 'i-lucide-layout-template',
        link: '/dashboard/templates'
      },
      {
        title: 'Agent Plugins',
        icon: 'i-lucide-plug-2',
        link: '/dashboard/plugins',
        requiredCapability: 'canManagePlugins',
        requiredTooltip: RBAC_TOOLTIPS.PLUGIN_MANAGEMENT
      },
      {
        title: 'Integrations',
        icon: 'i-lucide-plug',
        link: '/dashboard/integrations',
        requiredModule: 'ticketing'
      },
      {
        title: 'Telemetry Templates',
        icon: 'i-lucide-file-code',
        link: '/dashboard/telemetry/templates',
        requiredCapability: 'canManageEndpoints',
        requiredTooltip: RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT,
        requiredModule: 'telemetry'
      },
      {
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
        title: 'Users',
        icon: 'i-lucide-users-round',
        link: '/dashboard/users',
        requiredCapability: 'canManageUsers',
        requiredTooltip: RBAC_TOOLTIPS.USER_MANAGEMENT
      },
      {
        title: 'Organizations',
        icon: 'i-lucide-building-2',
        link: '/dashboard/organizations',
        requiredCapability: 'canManageOrganizations',
        requiredTooltip: RBAC_TOOLTIPS.ORGANIZATION_MANAGEMENT
      },
      {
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
        title: 'Certificates & Trust',
        icon: 'i-lucide-key-round',
        link: '/dashboard/admin/pki',
        requiredCapability: 'canManageActiveDirectory',
        requiredTooltip: RBAC_TOOLTIPS.IT_ADMIN
      },
      {
        title: 'System Settings',
        icon: 'i-lucide-sliders-horizontal',
        link: '/dashboard/admin/system-settings',
        requiredCapability: 'canAdministerSystem',
        requiredTooltip: RBAC_TOOLTIPS.SYSTEM_GOVERNANCE
      },
      {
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
    title: 'User Settings',
    icon: 'i-lucide-settings',
    link: '/dashboard/settings'
  },
  {
    title: 'Help',
    icon: 'i-lucide-circle-help',
    link: '/dashboard/help'
  }
]

/**
 * Every page's name by its link, from the sidebar above: the one definition the layout header builds the breadcrumb and
 * the browser tab title from, and that each page's heading repeats (`PageNames.test.ts` checks all three).
 */
export function navTitles(): Record<string, string> {
  const titles: Record<string, string> = {}
  for (const item of [...navMenu.flatMap(section => section.items), ...navMenuBottom]) {
    if ('link' in item && item.link) titles[item.link] = item.title
  }
  return titles
}
