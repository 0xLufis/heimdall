<script setup lang="ts">
/**
 * "Request access" for a Lua script: pick the right the script's run-as user lacks, see the scope
 * the grant would apply to (the script's own organisation), and say why. The request goes to a
 * manager of the script's organisation or a platform administrator.
 *
 * The rights are asked for this script (`GET access-rights?scriptId=`): a right its run-as user
 * already holds, by role or by a grant in force, is shown as held and cannot be requested, and one
 * with a request waiting cannot either. That state can change between loading and sending, so a
 * 409 from the backend is shown with its reason and the rights are read again.
 *
 * Props: open (v-model:open), script (`{ id, name, organizationId, runAsUserId, runAsUserName }`),
 *        existing (the script's requests: rights already granted or pending are not offered).
 * Emits `filed` with the new request, `conflict` when the backend answered 409 (the owner then
 * re-reads the script's requests, which is where a request filed elsewhere shows).
 */
import { computed, ref, watch } from 'vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { useLuaAccess } from '~/composables/useLuaAccess'
import StatusBadge from '~/components/common/StatusBadge.vue'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { REASON_MAX, policyWords, reasonError, requestBlocker, rightAllows, rightIsHeld, rightLabel, scopeLabel } from '~/utils/lua/access'
import type { LuaAccessRequest, LuaAccessRight, LuaScriptRecord } from '~/types/lua'

const props = withDefaults(defineProps<{
  open: boolean
  script: Pick<LuaScriptRecord, 'id' | 'name' | 'organizationId' | 'runAsUserId' | 'runAsUserName'> | null
  existing?: readonly LuaAccessRequest[]
}>(), { existing: () => [] })

const emit = defineEmits<{ 'update:open': [value: boolean]; filed: [request: LuaAccessRequest]; conflict: [] }>()

const api = useLuaAccess()
const rights = ref<LuaAccessRight[]>([])
const rightsError = ref('')
const loadingRights = ref(false)
const right = ref('')
const reason = ref('')
const touched = ref(false)
const sending = ref(false)
const sendError = ref('')

/** Why a right cannot be requested now: the run-as user holds it already, or a request for it waits. */
function unavailable(key: string): string {
  const entry = rights.value.find(r => r.right === key)
  return requestBlocker(entry ?? { right: key }, props.existing)
}
const held = (key: string) => rightIsHeld(rights.value.find(r => r.right === key) ?? { right: key }, props.existing)
const nothingToRequest = computed(() => rights.value.length > 0 && rights.value.every(r => !!unavailable(r.right)))

async function loadRights() {
  loadingRights.value = true
  rightsError.value = ''
  try {
    const scriptId = props.script?.id
    try {
      rights.value = (await api.listRights(scriptId)) || []
    } catch (caught) {
      // The per-script answer needs the script to be readable; without it the plain list still lets
      // the request be written, and the backend decides when it is sent.
      if (!scriptId) throw caught
      rights.value = (await api.listRights()) || []
    }
    if (!right.value || unavailable(right.value)) right.value = rights.value.find(r => !unavailable(r.right))?.right ?? ''
  } catch (caught) {
    rightsError.value = fetchErrorMessage(caught, 'The rights could not be loaded.')
  } finally {
    loadingRights.value = false
  }
}

watch(() => props.open, (isOpen) => {
  if (!isOpen) return
  right.value = ''
  reason.value = ''
  touched.value = false
  sendError.value = ''
  void loadRights()
}, { immediate: true })

// The script's requests can change while the dialog is open (hub event, a 409): never keep a right
// selected that can no longer be requested.
watch(() => props.existing, () => {
  if (right.value && unavailable(right.value)) right.value = rights.value.find(r => !unavailable(r.right))?.right ?? ''
})

const reasonProblem = computed(() => reasonError(reason.value))
const canSend = computed(() => !!props.script?.runAsUserId && !!right.value && !unavailable(right.value) && !reasonProblem.value && !sending.value)

async function send() {
  touched.value = true
  if (!props.script || !canSend.value) return
  sending.value = true
  sendError.value = ''
  try {
    const filed = await api.file(props.script.id, { right: right.value, reason: reason.value.trim() })
    emit('filed', filed)
    emit('update:open', false)
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode ?? asFetchError(caught)?.response?.status
    if (status === 409) {
      // Held or requested since the dialog loaded: say what the backend said and show the new state.
      sendError.value = fetchErrorMessage(caught, 'This right is already held or already requested.')
      // The owner re-reads the script's requests (`existing`): a request filed elsewhere is not "held".
      emit('conflict')
      await loadRights()
    } else {
      sendError.value = fetchErrorMessage(caught, 'The request could not be filed.')
    }
  } finally {
    sending.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="sm:max-w-lg" data-testid="lua-access-request-dialog">
      <DialogHeader>
        <DialogTitle>Request access</DialogTitle>
        <DialogDescription v-if="script">
          For “{{ script.name }}”. The script runs as {{ script.runAsUserName || 'no user' }}; ask for a right that user does not hold.
        </DialogDescription>
      </DialogHeader>

      <p v-if="script && !script.runAsUserId" class="rounded-md border border-amber-600/40 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200" data-testid="access-request-no-run-as">
        This script has no run-as user, so there is nobody to grant a right to. Save the script first: it then runs as you.
      </p>

      <form v-else class="space-y-4" @submit.prevent="send">
        <fieldset class="space-y-1.5">
          <legend class="text-xs font-medium text-foreground">Right</legend>
          <p v-if="loadingRights && !rights.length" class="text-xs text-muted-foreground" role="status">Loading the rights…</p>
          <p v-else-if="rightsError" class="text-xs text-rose-700 dark:text-rose-300">{{ rightsError }}</p>
          <div v-else class="divide-y divide-border rounded-md border border-border" role="radiogroup" aria-label="Right">
            <label
              v-for="r in rights"
              :key="r.right"
              class="flex items-start gap-2.5 px-3 py-2 text-xs"
              :class="unavailable(r.right) ? 'opacity-60 cursor-not-allowed' : 'cursor-pointer hover:bg-muted/40'"
              :data-right="r.right"
              :data-held="held(r.right) ? '' : undefined"
            >
              <input v-model="right" type="radio" name="lua-access-right" :value="r.right" :disabled="!!unavailable(r.right)" class="mt-0.5 accent-foreground">
              <span class="min-w-0">
                <span class="block text-[13px] text-foreground">{{ rightLabel(r.right) }} <span class="font-mono text-xs text-muted-foreground">{{ r.right }}</span></span>
                <span class="block text-muted-foreground">{{ rightAllows(r.right) }} Needs {{ policyWords(r.requiredPolicy) }} in the application.</span>
                <span v-if="unavailable(r.right)" class="mt-0.5 flex flex-wrap items-center gap-x-2 text-foreground">
                  <StatusBadge v-if="held(r.right)" plain tone="ok" label="Held" />
                  <span>{{ held(r.right) ? unavailable(r.right).replace(/^Held: /, '') : unavailable(r.right) }}</span>
                </span>
              </span>
            </label>
          </div>
          <p v-if="nothingToRequest" class="text-xs text-muted-foreground" data-testid="access-request-nothing">
            There is nothing to request: every right is held by the run-as user or already waits for a decision.
          </p>
        </fieldset>

        <div class="space-y-1">
          <p class="text-xs font-medium text-foreground">Scope</p>
          <p class="text-xs text-muted-foreground" data-testid="access-request-scope">
            {{ scopeLabel(script?.organizationId) }}. The grant covers writes in the script's own scope only, and only the script as it is now: editing its source invalidates the grant.
          </p>
        </div>

        <div class="space-y-1.5">
          <label for="lua-access-reason" class="text-xs font-medium text-foreground">Reason</label>
          <textarea
            id="lua-access-reason"
            v-model="reason"
            rows="4"
            :maxlength="REASON_MAX"
            placeholder="What the script does with this right, and why the run-as user cannot simply be given the role."
            class="w-full rounded-md border border-input bg-background px-3 py-2 text-[13px] text-foreground outline-none focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring/50 dark:bg-input/30"
            :aria-invalid="touched && !!reasonProblem"
            aria-describedby="lua-access-reason-hint"
            @blur="touched = true"
          />
          <p id="lua-access-reason-hint" class="flex justify-between gap-3 text-xs" :class="touched && reasonProblem ? 'text-rose-700 dark:text-rose-300' : 'text-muted-foreground'">
            <span>{{ touched && reasonProblem ? reasonProblem : 'The approver reads this. It is kept in the audit log.' }}</span>
            <span class="tabular-nums shrink-0">{{ reason.trim().length }} / {{ REASON_MAX }}</span>
          </p>
        </div>

        <p v-if="sendError" class="rounded-md border border-rose-600/40 bg-rose-500/10 px-3 py-2 text-xs text-rose-800 dark:text-rose-300" role="alert" data-testid="access-request-error">{{ sendError }}</p>

        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" size="sm" :disabled="sending" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" size="sm" :disabled="!canSend" data-testid="access-request-send">{{ sending ? 'Sending…' : 'Send request' }}</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
