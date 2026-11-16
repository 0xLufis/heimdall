import type { Component } from 'vue'

/**
 * Shared option shape for the one-of-few controls (`SegmentedControl`, `ChipGroup`).
 *
 * `tone` colours the *selected* state only and is reserved for options that are a status scale
 * (priority, severity, health). Leave it out for anything else: a view switch or a sort order is neutral.
 */
export type ChoiceValue = string | number | boolean | null

export type ChoiceTone = 'neutral' | 'success' | 'info' | 'warning' | 'danger'

export interface ChoiceOption<T extends ChoiceValue = ChoiceValue> {
  value: T
  label: string
  icon?: Component
  tone?: ChoiceTone
  /** Selected-state classes when an existing status colour has to be kept exactly (overrides `tone`). */
  activeClass?: string
  disabled?: boolean
  /** Tooltip; also the accessible name when the control is `iconOnly`. */
  title?: string
  /** Shown after the label in a chip (e.g. number of matching rows). */
  count?: number | string
  /** Becomes `data-testid` on the option's button. */
  testId?: string
}

/** Selected-state classes per tone, readable in both themes. */
export const choiceToneClass: Record<ChoiceTone, string> = {
  neutral: 'bg-background text-foreground border-border dark:bg-slate-700 dark:border-slate-600',
  success: 'bg-emerald-500/15 text-emerald-800 border-emerald-600/40 dark:text-emerald-300',
  info: 'bg-sky-500/15 text-sky-800 border-sky-600/40 dark:text-sky-200',
  warning: 'bg-amber-500/15 text-amber-900 border-amber-600/50 dark:text-amber-300',
  danger: 'bg-rose-500/15 text-rose-800 border-rose-600/50 dark:text-rose-300',
}

/** Index of the next enabled option when moving `step` (+1 / -1) from `from`, wrapping around. */
export function nextEnabledIndex(options: readonly { disabled?: boolean }[], from: number, step: 1 | -1): number {
  const n = options.length
  for (let i = 1; i <= n; i++) {
    const idx = (((from + step * i) % n) + n) % n
    if (!options[idx]?.disabled) return idx
  }
  return from
}

/** One entry of a `SearchableSelect`. */
export interface SearchableSelectOption<V extends string | number = string | number> {
  id: V
  label: string
  /** Second line: line, department, code. Also searched. */
  sublabel?: string
  disabled?: boolean
}
