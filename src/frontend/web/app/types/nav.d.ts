/** A sidebar entry's message key: `nav.items.<key>` holds its name in every language. */
export type NavItemKey = keyof import('~/locales').Messages['nav']['items']

export interface NavLink {
  /** Message key of the name (`nav.items.<key>`); `title` is the English name, the one the tests and the launcher match. */
  key?: NavItemKey
  title: string
  link: string
  icon?: string
  new?: boolean
  external?: boolean
  target?: string
  requiredCapability?: string
  requiredTooltip?: string
  hideWhenUnauthorized?: boolean
  /** Shows a live count after the title: `luaApprovals` = Lua access requests awaiting the viewer's decision. */
  countKey?: 'luaApprovals'
  requiredModule?: 'core' | 'ticketing' | 'inventory' | 'telemetry'
}

export interface NavSectionTitle {
  heading: string
  requiredModule?: 'core' | 'ticketing' | 'inventory' | 'telemetry'
}

export interface NavGroup {
  title: string
  icon?: string
  new?: boolean
  children: NavLink[]
  requiredModule?: 'core' | 'ticketing' | 'inventory' | 'telemetry'
}

export interface NavMenu {
  /** Stable key of the section (its collapse state is persisted under it). */
  id: string
  heading: string
  items: NavMenuItems
  requiredModule?: 'core' | 'ticketing' | 'inventory' | 'telemetry'
}

export declare type NavMenuItems = (NavLink | NavGroup | NavSectionTitle)[]
