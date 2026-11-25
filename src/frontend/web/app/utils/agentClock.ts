/**
 * How far an agent's clock is off the backend's: `agentClockOffsetSeconds` of `GET /api/v1/ClientPc`, the
 * receive time of the agent's latest live report minus the time the agent wrote into it (positive when the
 * agent is behind). Null when the backend has had no live report of the PC since it started: then nothing is
 * shown, never a guess.
 *
 * Signed commands carry the backend's time, and the agent allows 5 minutes of difference either way
 * (`CommandEnvelope.MaxClockSkew`, the backend's `AgentClock.Tolerance`). An agent more than that behind rejects
 * every command as issued in the future; one more than that ahead takes commands for expired that much early.
 * Both last until its clock is synchronised, and the backend records an `AgentClock` event when a PC crosses
 * the tolerance either way.
 */

/** `CommandEnvelope.MaxClockSkew` (src/shared/Heimdall.Contracts/Security/CommandEnvelope.cs) in seconds. */
export const AGENT_CLOCK_TOLERANCE_SECONDS = 300

/** The offset as a number of seconds, or null when the backend sent none (or something that is not one). */
export function agentClockOffset(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null
}

/** "10 min 3 s" / "7 h 59 min", the backend's wording (`AgentClock.Describe`). */
export function clockOffsetAmount(offsetSeconds: number): string {
  const size = Math.round(Math.abs(offsetSeconds))
  if (size >= 3600) return `${Math.floor(size / 3600)} h ${Math.floor((size % 3600) / 60)} min`
  return `${Math.floor(size / 60)} min ${size % 60} s`
}

export interface AgentClockSkew {
  offsetSeconds: number
  /** True when the agent's clock is behind the backend's. */
  behind: boolean
  /** "Clock 10 min 3 s behind" */
  label: string
  /** Why it matters: the agent rejects signed commands until its clock is synchronised. */
  hint: string
}

/** The clock difference worth showing: beyond the tolerance, else null (also for an unknown offset). */
export function agentClockSkew(offsetSeconds: unknown): AgentClockSkew | null {
  const offset = agentClockOffset(offsetSeconds)
  if (offset === null || Math.abs(offset) <= AGENT_CLOCK_TOLERANCE_SECONDS) return null
  const behind = offset > 0
  const amount = clockOffsetAmount(offset)
  const allowed = `${AGENT_CLOCK_TOLERANCE_SECONDS / 60} min of difference are allowed`
  return {
    offsetSeconds: offset,
    behind,
    label: `Clock ${amount} ${behind ? 'behind' : 'ahead'}`,
    hint: behind
      ? `The agent's clock is ${amount} behind the backend's (${allowed}): it rejects signed commands as issued in the future until its clock is synchronised (NTP).`
      : `The agent's clock is ${amount} ahead of the backend's (${allowed}): it rejects signed commands as expired ${amount} early until its clock is synchronised (NTP).`
  }
}
