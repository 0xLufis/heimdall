import type { ChoiceOption, ChoiceTone } from '~/lib/choice'
import { SEVERITY_HINTS, TASK_PRIORITIES, TASK_SEVERITIES } from '~/utils/taskBoardView'

/**
 * Option lists for the two status scales, in scale order and with the status colours used by the badges
 * (`getAndonPriorityStyle`, `severityBadge`). Feed them to `SegmentedControl` / `ChipGroup`.
 */
export const PRIORITY_TONES: Record<string, ChoiceTone> = {
  Low: 'neutral',
  Medium: 'info',
  High: 'warning',
  Critical: 'danger',
}

const SEVERITY_ACTIVE: Record<string, string> = {
  Minor: 'bg-background text-foreground border-border dark:bg-slate-700 dark:border-slate-600',
  Moderate: 'bg-sky-500/15 text-sky-800 border-sky-600/40 dark:text-sky-200',
  Major: 'bg-orange-500/15 text-orange-800 border-orange-600/40 dark:text-orange-300',
  Critical: 'bg-fuchsia-500/15 text-fuchsia-800 border-fuchsia-600/40 dark:text-fuchsia-300',
}

/** Priority options (Low → Critical by default); pass the list when a screen offers a subset or labels of its own. */
export function priorityOptions<T extends string = string>(
  values: readonly T[] = TASK_PRIORITIES as unknown as readonly T[],
  label: (value: T) => string = v => v,
): ChoiceOption<T>[] {
  return values.map(value => ({ value, label: label(value), tone: PRIORITY_TONES[value] ?? 'neutral' }))
}

/** Task severity options (Minor → Critical) with the impact hint as tooltip. */
export function severityOptions<T extends string = string>(
  values: readonly T[] = TASK_SEVERITIES as unknown as readonly T[],
): ChoiceOption<T>[] {
  return values.map(value => ({
    value,
    label: value,
    activeClass: SEVERITY_ACTIVE[value],
    title: (SEVERITY_HINTS as Record<string, string>)[value],
  }))
}
