/**
 * What an empty list says (UI review r10, first run): "no match" wording only when a filter is set; otherwise the
 * list is empty and the text says what to do next. A user without an organisation sees no plant data and is told
 * how to get access instead of a filter message.
 */

import { currentAppLocale, translate } from '~/composables/useAppI18n'

/** Shown wherever a user without any organisation membership meets an empty list (English; see `noMembershipMessage`). */
export const NO_MEMBERSHIP_MESSAGE = 'You are not a member of an organisation yet: ask an administrator to add you.'

/** {@link NO_MEMBERSHIP_MESSAGE} in the current language. */
export function noMembershipMessage(): string {
  return translate(currentAppLocale(), 'common.empty.noMembership')
}

export type EmptyListReason = 'filtered' | 'no-organisation' | 'empty'

export interface EmptyListCopy {
  reason: EmptyListReason
  title: string
  description: string
}

export interface EmptyListInput {
  /**
   * Noun of the rows as the sentence needs it in the current language: English plural ("stations", "parts"),
   * Hungarian singular nominative ("állomás", "alkatrész"; no plural after *nincs*). Callers pass a translated text.
   */
  noun: string
  /** A search or filter narrows the list (not the page's default view). */
  hasFilters: boolean
  /** The caller has an active organisation (or plant-wide access). */
  hasOrganization: boolean
  /** The next step for an empty organisation ("Pin the first station on the plant map ..."). */
  nextStep: string
}

const tr = (key: 'common.empty.filtered' | 'common.empty.filteredHint' | 'common.empty.noneToShow' | 'common.empty.noneYet', params?: Record<string, string>) =>
  translate(currentAppLocale(), key, params)

/** The title and description of an empty list in the current language, see the file comment. */
export function emptyListCopy(input: EmptyListInput): EmptyListCopy {
  if (input.hasFilters) {
    return { reason: 'filtered', title: tr('common.empty.filtered', { noun: input.noun }), description: tr('common.empty.filteredHint') }
  }
  if (!input.hasOrganization) {
    return { reason: 'no-organisation', title: tr('common.empty.noneToShow', { noun: input.noun }), description: noMembershipMessage() }
  }
  return { reason: 'empty', title: tr('common.empty.noneYet', { noun: input.noun }), description: input.nextStep }
}
