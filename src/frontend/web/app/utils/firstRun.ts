/**
 * What an empty list says (UI review r10, first run): "no match" wording only when a filter is set; otherwise the
 * list is empty and the text says what to do next. A user without an organisation sees no plant data and is told
 * how to get access instead of a filter message.
 */

/** Shown wherever a user without any organisation membership meets an empty list. */
export const NO_MEMBERSHIP_MESSAGE = 'You are not a member of an organisation yet: ask an administrator to add you.'

export type EmptyListReason = 'filtered' | 'no-organisation' | 'empty'

export interface EmptyListCopy {
  reason: EmptyListReason
  title: string
  description: string
}

export interface EmptyListInput {
  /** Plural noun of the rows ("stations", "machine groups", "parts"). */
  noun: string
  /** A search or filter narrows the list (not the page's default view). */
  hasFilters: boolean
  /** The caller has an active organisation (or plant-wide access). */
  hasOrganization: boolean
  /** The next step for an empty organisation ("Pin the first station on the plant map ..."). */
  nextStep: string
}

/** The title and description of an empty list, see the file comment. */
export function emptyListCopy(input: EmptyListInput): EmptyListCopy {
  if (input.hasFilters) {
    return { reason: 'filtered', title: `No ${input.noun} match the current filters.`, description: 'Clear the search or filters to see all of them.' }
  }
  if (!input.hasOrganization) {
    return { reason: 'no-organisation', title: `No ${input.noun} to show.`, description: NO_MEMBERSHIP_MESSAGE }
  }
  return { reason: 'empty', title: `No ${input.noun} yet.`, description: input.nextStep }
}
