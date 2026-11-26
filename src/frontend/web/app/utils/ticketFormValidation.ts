/**
 * Validation of the New ticket form, checked all at once so the page can mark every missing field
 * inline (not one toast per submit). The station is required: a ticket without one cannot be routed
 * to the station's responsible engineer and is missing from the station's history.
 */
export interface NewTicketFormFields {
  stationId: string
  title: string
  description: string
}

export type NewTicketField = keyof NewTicketFormFields

export type NewTicketErrors = Partial<Record<NewTicketField, string>>

/** The fields in the order they appear on the page; the first invalid one gets the focus. */
export const NEW_TICKET_FIELD_ORDER: readonly NewTicketField[] = ['stationId', 'title', 'description']

export function validateNewTicket(form: NewTicketFormFields): NewTicketErrors {
  const errors: NewTicketErrors = {}
  if (!form.stationId.trim()) errors.stationId = 'Choose the station the fault is on.'
  if (!form.title.trim()) errors.title = 'Enter a title for the incident.'
  if (!form.description.trim()) errors.description = 'Describe the observed symptoms and failure.'
  return errors
}

/** The first field with an error, in page order, or null when the form is valid. */
export function firstInvalidField(errors: NewTicketErrors): NewTicketField | null {
  return NEW_TICKET_FIELD_ORDER.find(f => errors[f]) ?? null
}
