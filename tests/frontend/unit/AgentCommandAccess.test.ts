import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { mount } from '@vue/test-utils'
import { ref } from 'vue'
import { canOpenCommandDialog } from '~/utils/agentCommandAccess'
import ControllerCard from '~/components/controllers/ControllerCard.vue'

/**
 * The agent command dialog queues UPDATE_CONFIG (backend: EndpointConfigManagement) and FILE_CHECK (RemoteExecution).
 * The buttons that open it need either policy: the client card asked for RemoteExecution, so a Controls Engineer
 * (endpoint configuration without remote execution) could not reach configuration updates from it
 * (follow-up client-card-permissions).
 */
const repo = path.resolve(__dirname, '../../..')
const stubs = {
  NuxtLink: { props: ['to'], template: '<a><slot /></a>' },
  Badge: { template: '<span><slot /></span>' }
}
const pc = { id: 'pc-1', name: 'IPC-1', hostname: 'ipc-1', macAddress: '02:00:00:00:00:01', telemetry: { isOnline: true }, controlledMachines: [] } as any

describe('who may open the agent command dialog', () => {
  beforeEach(() => {
    vi.stubGlobal('$fetch', vi.fn(async () => []))
    vi.stubGlobal('useState', (_key: string, init?: () => any) => ref(init ? init() : undefined))
    vi.stubGlobal('useRuntimeConfig', () => ({ public: {} }))
  })
  afterEach(() => vi.unstubAllGlobals())

  it('either policy is enough: the dialog checks the chosen command\'s own', () => {
    expect(canOpenCommandDialog({ canManageEndpoints: true, canExecuteRemote: false })).toBe(true)
    expect(canOpenCommandDialog({ canManageEndpoints: false, canExecuteRemote: true })).toBe(true)
    expect(canOpenCommandDialog({ canManageEndpoints: false, canExecuteRemote: false })).toBe(false)
    expect(canOpenCommandDialog({})).toBe(false)
  })

  it('the backend policies are as the helper says (AgentCommandController)', () => {
    const controller = fs.readFileSync(path.join(repo, 'src/backend/Heimdall.Backend.Api/Controllers/V1/AgentCommandController.cs'), 'utf8')
    expect(controller).toMatch(/update-config"\)\]\s*\[Authorize\(Policy = AuthorizationPolicies\.EndpointConfigManagement\)\]/)
    expect(controller).toMatch(/file-check"\)\]\s*\[Authorize\(Policy = AuthorizationPolicies\.RemoteExecution\)\]/)
    const modal = fs.readFileSync(path.join(repo, 'src/frontend/web/app/components/controllers/ControllerCommandModal.vue'), 'utf8')
    expect(modal).toContain("commandType.value === 'UPDATE_CONFIG' ? 'canManageEndpoints' : 'canExecuteRemote'")
  })

  it('a Controls Engineer opens it from the client card; remote view stays remote execution', async () => {
    const engineer = mount(ControllerCard, { props: { pc, canManageEndpoints: true, canExecuteRemote: false }, global: { stubs } })
    const queueButton = (w: ReturnType<typeof mount>) => w.findAll('button').find(b => b.text().includes('Queue Command'))!
    const queue = queueButton(engineer)
    expect(queue.attributes('disabled')).toBeUndefined()
    await queue.trigger('click')
    expect(engineer.emitted('queue-command')).toHaveLength(1)
    expect(engineer.findAll('button').find(b => b.text().includes('Remote'))!.attributes('disabled')).toBeDefined()

    const viewer = mount(ControllerCard, { props: { pc, canManageEndpoints: false, canExecuteRemote: false }, global: { stubs } })
    const locked = queueButton(viewer)
    expect(locked.attributes('disabled')).toBeDefined()
    await locked.trigger('click')
    expect(viewer.emitted('queue-command')).toBeUndefined()
  })

  it('the telemetry stream page opens it on the same rule', () => {
    const page = fs.readFileSync(path.join(repo, 'src/frontend/web/app/pages/dashboard/telemetry/stream.vue'), 'utf8')
    expect(page).toContain(':has-permission="canOpenCommandDialog({ canManageEndpoints, canExecuteRemote })"')
    expect(page).not.toMatch(/capability="canExecuteRemote"[\s\S]{0,200}commandModalOpen = true/)
  })
})
