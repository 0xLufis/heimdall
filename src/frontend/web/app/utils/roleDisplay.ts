import { DEFAULT_ROLE, isKnownRole, normalizeRole } from '../../shared/roles'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/**
 * The role catalogue's name of a role in the current language ("Maintenance Technician" / "Karbantartó"), for what
 * the UI shows. `roleLabel` of `~/utils/roles` stays the English catalogue name (the BFF and policy texts use it);
 * the translations are `common.roles.<role>` in `app/locales`. An unknown role is shown as stored, no role as the
 * default role. Reactive when read in a render or computed.
 */
export function localizedRoleLabel(role: unknown): string {
  const r = normalizeRole(role)
  if (isKnownRole(r)) return translate(currentAppLocale(), `common.roles.${r}`)
  return r || translate(currentAppLocale(), `common.roles.${DEFAULT_ROLE}`)
}
