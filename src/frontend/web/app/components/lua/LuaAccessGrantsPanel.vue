<script setup lang="ts">
/**
 * Grants and access requests of one Lua script: which grants are in force, who approved them and
 * until when, what is waiting for a decision, and what was closed. Says that an edit of the source
 * invalidates grants. Refreshes live on the hub's `LuaAccessRequestChanged`.
 *
 * Props: script (the script record), canRequest (script authors: EngineeringAdministration).
 * Exposes `requests` (for the save confirmation) and `reload()`.
 */
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { KeyRound } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import EmptyState from '~/components/common/EmptyState.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import LuaAccessRequestDialog from '~/components/lua/LuaAccessRequestDialog.vue'
import LuaAccessDecisionDialog from '~/components/lua/LuaAccessDecisionDialog.vue'
import { useLuaAccess, useLuaApprovalCount } from '~/composables/useLuaAccess'
import { useAuthSession } from '~/composables/useAuthSession'
import { fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import { roleSatisfies } from '~/utils/roles'
import {
  expiryText, requestActions, requestState, rightLabel, sortRequests, upsertRequest,
  type LuaAccessActionKind
} from '~/utils/lua/access'
import type { LuaAccessRequest, LuaScriptRecord } from '~/types/lua'

const props = withDefaults(defineProps<{
  script: Pick<LuaScriptRecord, 'id' | 'name' | 'organizationId' | 'runAsUserId' | 'runAsUserName'> | null
  canRequest?: boolean
}>(), { canRequest: false })

const emit = defineEmits<{ changed: [requests: LuaAccessRequest[]] }>()

const api = useLuaAccess()
const approvals = useLuaApprovalCount()
const { user, userRole } = useAuthSession()
const viewer = computed(() => ({
  userId: (user.value as { id?: string } | null)?.id ?? null,
  mayManage: roleSatisfies(userRole.value, 'SystemAdministration') || roleSatisfies(userRole.value, 'OrganizationManagement')
}))

const requests = ref<LuaAccessRequest[]>([])
const loaded = ref(false)
const loadError = ref('')
const showClosed = ref(false)

async function load() {
  const id = props.script?.id
  if (!id) {
    requests.value = []
    loaded.value = true
    return
  }
  try {
    const rows = await api.listForScript(id)
    if (props.script?.id !== id) return
    requests.value = Array.isArray(rows) ? rows : []
    loadError.value = ''
  } catch (caught) {
    if (props.script?.id !== id) return
    loadError.value = fetchErrorMessage(caught, 'The grants could not be loaded.')
  } finally {
    loaded.value = true
    emit('changed', requests.value)
  }
}
watch(() => props.script?.id, () => { loaded.value = false; requests.value = []; void load() }, { immediate: true })

const sorted = computed(() => sortRequests(requests.value))
const open = computed(() => sorted.value.filter(r => r.status === 'Pending' || (r.status === 'Approved' && r.inForce)))
const closed = computed(() => sorted.value.filter(r => !open.value.includes(r)))
const inForceCount = computed(() => requests.value.filter(r => r.status === 'Approved' && r.inForce).length)
const shown = computed(() => (showClosed.value ? sorted.value : open.value))

// ── Actions ─────────────────────────────────────────────────────────────────
const requesting = ref(false)
const deciding = ref<{ request: LuaAccessRequest; action: LuaAccessActionKind } | null>(null)

function applied(request: LuaAccessRequest) {
  requests.value = upsertRequest(requests.value, request)
  emit('changed', requests.value)
  void approvals.refresh()
  // The decision flags of the other rows can change with this one (a new grant closes a duplicate): re-read.
  void load()
}

let unsubscribe: (() => void) | null = null
onMounted(() => {
  unsubscribe = api.onChanged((request) => {
    if (request.scriptId !== props.script?.id) return
    requests.value = upsertRequest(requests.value, request)
    emit('changed', requests.value)
    void load()
  })
})
onBeforeUnmount(() => unsubscribe?.())

defineExpose({ requests, reload: load })
</script>

<template>
  <div class="space-y-3" data-testid="lua-access-grants">
    <div class="flex flex-wrap items-start justify-between gap-3">
      <p class="text-xs text-muted-foreground max-w-prose">
        A grant lets this script make writes its run-as user may not. It belongs to the script as it was approved:
        <span class="text-foreground">saving the script with a changed source invalidates its grants and pending requests.</span>
      </p>
      <Button
        v-if="canRequest"
        size="sm" variant="outline" class="h-8 shrink-0"
        :disabled="!script?.runAsUserId"
        :title="script?.runAsUserId ? '' : 'The script has no run-as user: save it first.'"
        data-testid="lua-request-access"
        @click="requesting = true"
      >Request access</Button>
    </div>

    <p v-if="!loaded" class="text-[13px] text-muted-foreground" role="status">Loading the grants…</p>
    <p v-else-if="loadError" class="text-[13px] text-muted-foreground" data-testid="lua-access-error">{{ loadError }}</p>
    <EmptyState
      v-else-if="!requests.length"
      compact
      :icon="KeyRound"
      title="No grants and no requests."
      description="The script writes what its run-as user may write in the application."
    />
    <template v-else>
      <p v-if="!open.length" class="text-[13px] text-muted-foreground" data-testid="lua-access-none-open">No grant is in force and nothing is waiting for a decision.</p>
      <ul v-if="shown.length" class="divide-y divide-border rounded-md border border-border">
        <li v-for="r in shown" :key="r.id" class="px-3 py-2.5 space-y-1.5" data-testid="lua-access-row" :data-status="r.status" :data-in-force="r.inForce">
          <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
            <span class="text-[13px] font-medium text-foreground">{{ rightLabel(r.right) }}</span>
            <span class="font-mono text-xs text-muted-foreground">{{ r.right }}</span>
            <StatusBadge plain :tone="requestState(r).tone" :label="requestState(r).label" />
            <span v-if="r.status === 'Approved'" class="text-xs text-muted-foreground tabular-nums" data-testid="lua-access-expiry">{{ expiryText(r, formatDateTime) }}</span>
            <span class="ml-auto inline-flex flex-wrap items-center gap-1.5">
              <Button
                v-for="a in requestActions(r, viewer)"
                :key="a.action"
                size="sm"
                :variant="a.action === 'approve' ? 'default' : 'outline'"
                class="h-7 px-2.5 text-xs"
                :disabled="a.disabled"
                :title="a.reason"
                :data-action="a.action"
                @click="deciding = { request: r, action: a.action }"
              >{{ a.label }}</Button>
            </span>
          </div>
          <p class="text-xs text-muted-foreground">
            Requested by <EntityLink kind="user" :id="r.requestedByUserId" :label="r.requestedByName || r.requestedByUserId" plain class="text-foreground" /> on {{ formatDateTime(r.requestedAt) }}<template v-if="r.decidedByUserId">
              · {{ r.status === 'Rejected' ? 'rejected' : 'approved' }} by <EntityLink kind="user" :id="r.decidedByUserId" :label="r.decidedByName || r.decidedByUserId" plain class="text-foreground" /> on {{ formatDateTime(r.decidedAt) }}</template><template v-if="r.closedAt">
              · closed by {{ r.closedByName || r.closedByUserId || 'the system' }} on {{ formatDateTime(r.closedAt) }}</template>
          </p>
          <p class="text-[13px] text-foreground whitespace-pre-wrap [overflow-wrap:anywhere]">{{ r.reason }}</p>
          <p v-if="r.decisionNote" class="text-xs text-muted-foreground [overflow-wrap:anywhere]">Decision note: {{ r.decisionNote }}</p>
          <p v-if="r.closedNote" class="text-xs text-muted-foreground [overflow-wrap:anywhere]">Closed: {{ r.closedNote }}</p>
          <p
            v-if="r.status === 'Pending' && requestActions(r, viewer)[0]?.disabled"
            class="text-xs text-muted-foreground"
            data-testid="lua-access-cannot-decide"
          >You cannot decide it: {{ requestActions(r, viewer)[0]?.reason }}</p>
        </li>
      </ul>
      <button
        v-if="closed.length"
        type="button"
        class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground"
        data-testid="lua-access-toggle-closed"
        @click="showClosed = !showClosed"
      >{{ showClosed ? 'Hide closed requests' : `Show ${closed.length} closed ${closed.length === 1 ? 'request' : 'requests'}` }}</button>
    </template>

    <p v-if="loaded && !loadError && inForceCount" class="sr-only" data-testid="lua-access-in-force-count">{{ inForceCount }} in force</p>

    <LuaAccessRequestDialog v-model:open="requesting" :script="script" :existing="requests" @filed="applied" @conflict="load" />
    <LuaAccessDecisionDialog
      :open="!!deciding"
      :request="deciding?.request ?? null"
      :action="deciding?.action ?? 'approve'"
      @update:open="!$event && (deciding = null)"
      @done="applied"
    />
  </div>
</template>
