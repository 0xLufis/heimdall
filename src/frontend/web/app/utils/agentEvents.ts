/**
 * Stored agent events (`GET /api/v1/ClientPc/{id}/agent-events`) as the event lists name them. Sources the
 * backend records itself get a word that says what the event is: `AgentCommand` is the agent's outcome of a
 * command (executed, failed or rejected, and why), `AgentClock` the backend noticing that the agent's clock went
 * beyond, or came back within, the 5 minutes signed commands allow. Any other source is split into words.
 */
const AGENT_EVENT_SOURCE_LABELS: Record<string, string> = {
  AgentCommand: 'Command outcome',
  AgentClock: 'Clock offset'
}

/** `AgentLifecycle` -> "Agent Lifecycle"; the sources above by their label; '' without a source. */
export function agentEventSourceLabel(source: string | null | undefined): string {
  const key = String(source ?? '').trim()
  if (!key) return ''
  return AGENT_EVENT_SOURCE_LABELS[key]
    ?? key.replace(/[_-]+/g, ' ').replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/\s+/g, ' ').trim()
}
