import { defineEventHandler } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'

/**
 * The caller's error catalog (`GET /api/v1/ticket-templates/catalog`): current revision (what PLC programs
 * report as `catalogVersion`), definition count and the revision history, newest first.
 */
export default defineEventHandler(async (event) => backendFetch(event, 'ticket-templates/catalog', { query: { limit: 20 } }))
