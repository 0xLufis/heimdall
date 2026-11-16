import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { describeAgentCommandError, COMMAND_SIGNING_UNAVAILABLE_STATUS } from '~/utils/agentCommandErrors'

// The backend signs every queued agent command (AgentCommandController, push-agent-master-policy);
// the web app sends no signature and explains the 503 the backend gives without a signing key.
const web = (relative: string) => fs.readFileSync(path.resolve(__dirname, '../../../src/frontend/web', relative), 'utf-8')

describe('agent command signing', () => {
  it('explains a missing signing key instead of a generic failure', () => {
    expect(describeAgentCommandError({ statusCode: COMMAND_SIGNING_UNAVAILABLE_STATUS })).toMatch(/HEIMDALL_MASTER_PRIVATE_KEY/)
    expect(describeAgentCommandError({ status: 403 })).toMatch(/not allowed/)
    expect(describeAgentCommandError({ statusCode: 400, data: { message: 'Configuration payload is required.' } })).toBe('Configuration payload is required.')
    expect(describeAgentCommandError(null, 'fallback')).toBe('fallback')
  })

  it('no client sends a command signature any more', () => {
    for (const file of [
      'app/composables/useControllers.ts',
      'app/components/controllers/ControllerCommandModal.vue',
      'app/components/controllers/ControllerTelemetryCard.vue',
      'app/pages/dashboard/telemetry/configure.vue',
      'server/api/telemetry/dispatch.ts'
    ]) {
      expect(web(file), file).not.toMatch(/signature\s*:/)
    }
  })

  it('reaches agent commands and crash reports from the Clients page panel (the unmounted ClientDetailsModal is gone)', () => {
    expect(fs.existsSync(path.resolve(__dirname, '../../../src/frontend/web/app/components/dashboard/ClientDetailsModal.vue'))).toBe(false)
    const card = web('app/components/controllers/ControllerTelemetryCard.vue')
    expect(card).toContain('<AgentCrashReportsPanel')
    expect(card).toContain("emit('queue-command', controller)")
    expect(web('app/pages/dashboard/clients/index.vue')).toMatch(/<ControllerTelemetryCard[\s\S]*?@queue-command="handleQueueCommand"/)
  })
})
