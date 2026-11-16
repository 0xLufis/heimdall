import { defineEventHandler, getRouterParam, getQuery, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'

export type AgentCommandStatus = 'queued' | 'delivered' | 'completed' | 'failed'

/** A queued or past agent command. Payloads and signatures are never part of it (they can hold secrets). */
export interface AgentCommandListItem {
  id: string
  type: string
  status: AgentCommandStatus
  createdAt: string
  createdBy: string | null
  deliveredAt: string | null
  completedAt: string | null
  result: string | null
  summary: string
}

export interface AgentCommandListResponse {
  items: AgentCommandListItem[]
}

const single = (value: unknown): string | undefined =>
  typeof value === 'string' && value.trim() !== '' ? value.trim() : undefined

/**
 * A client PC's agent commands, newest first (`GET /api/v1/AgentCommand/{id}`), as the caller: `status`
 * (`queued` | `delivered` | `completed` | `failed` | `all`) and `limit` are passed through. Needs the policy
 * that queues configuration commands (EndpointConfigManagement), like the backend endpoint.
 */
export default defineEventHandler(async (event): Promise<AgentCommandListResponse> => {
  await requirePolicy(event, 'EndpointConfigManagement')
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Client PC id is required.' })
  const query = getQuery(event)
  const forwarded: Record<string, string> = {}
  for (const key of ['status', 'limit'] as const) {
    const value = single(query[key])
    if (value !== undefined) forwarded[key] = value
  }
  return await backendFetch<AgentCommandListResponse>(event, `AgentCommand/${encodeURIComponent(id)}`, { query: forwarded })
})
