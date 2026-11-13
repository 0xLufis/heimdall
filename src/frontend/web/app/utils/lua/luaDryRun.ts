import type { LuaExecutionResult, LuaRecordedWrite } from '~/types/lua'

/** One recorded dry-run write as a line: `tickets.create → 1111… (title: "Leak", priority: "High")`. */
export function describeRecordedWrite(write: LuaRecordedWrite): string {
  const args = Object.entries(write.arguments ?? {})
    .map(([k, v]) => `${k}: ${typeof v === 'string' ? JSON.stringify(v) : JSON.stringify(v ?? null)}`)
    .join(', ')
  return `${write.operation}${write.target ? ` → ${write.target}` : ''}${args ? ` (${args})` : ''}`
}

/** Summary line of a run's writes: what a dry run held back, or that a real run applied them. */
export function dryRunSummary(result: Pick<LuaExecutionResult, 'dryRun' | 'recordedWrites' | 'droppedWrites'> | null | undefined): string | null {
  if (!result?.dryRun) return null
  const recorded = result.recordedWrites?.length ?? 0
  const dropped = result.droppedWrites ?? 0
  if (recorded + dropped === 0) return 'Dry run: the script made no writes.'
  const total = recorded + dropped
  return `Dry run: ${total} write${total === 1 ? '' : 's'} recorded, none applied${dropped ? ` (${dropped} beyond the recording limit not listed)` : ''}.`
}
