<script setup lang="ts">
/**
 * Inviting someone to create an account, from the Users page: organisation, e-mail address, the
 * member role in that organisation and (user administrators only) the account's Heimdall role.
 * The result is a one-time link the inviter hands over; no e-mail is sent.
 *
 * Data: `GET /api/organizations` (those with `canInvite`), `POST /api/organizations/<id>/invitations`.
 * Emits `invited` with the issued invitation.
 */
import { computed, ref, watch } from 'vue'
import { Dialog, DialogDescription, DialogFooter, DialogHeader, DialogScrollContent, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import InvitationLinkNotice from '~/components/organizations/InvitationLinkNotice.vue'
import { useAuthSession } from '~/composables/useAuthSession'
import { DEFAULT_ROLE, grantableRoles, roleLabel } from '~/utils/roles'
import { fetchErrorMessage } from '~/utils/fetchError'
import type { IssuedInvitation } from '~/utils/invitations'

const props = defineProps<{ open: boolean }>()
const emit = defineEmits<{ 'update:open': [value: boolean]; invited: [result: IssuedInvitation] }>()

interface Organisation { id: string; name: string; canInvite?: boolean }
const MEMBER_ROLE_OPTIONS = [{ value: 'member', label: 'Member' }, { value: 'admin', label: 'Admin' }, { value: 'owner', label: 'Owner' }]

const { userRole, canManageUsers } = useAuthSession()
const organisations = ref<Organisation[]>([])
const loading = ref(false)
const loadError = ref('')
const organisationId = ref('')
const email = ref('')
const memberRole = ref('member')
const accountRole = ref<string>(DEFAULT_ROLE)
const submitting = ref(false)
const error = ref('')
const issued = ref<IssuedInvitation | null>(null)

// Only user administrators assign a role at invitation; everyone else invites a `user`.
const accountRoleOptions = computed(() => {
  const roles = canManageUsers.value ? grantableRoles(userRole.value) : []
  return [...new Set([DEFAULT_ROLE, ...roles])].map(role => ({ id: role, label: roleLabel(role) }))
})
const organisationOptions = computed(() => organisations.value.map(o => ({ id: o.id, label: o.name })))

async function load() {
  loading.value = true
  loadError.value = ''
  try {
    const res = await $fetch<{ organizations: Organisation[] }>('/api/organizations')
    organisations.value = (res?.organizations || []).filter(o => o.canInvite)
    if (!organisations.value.some(o => o.id === organisationId.value)) organisationId.value = organisations.value.length === 1 ? organisations.value[0]!.id : ''
  } catch (caught) {
    loadError.value = fetchErrorMessage(caught, 'The organisations could not be loaded.')
  } finally {
    loading.value = false
  }
}

watch(() => props.open, (open) => {
  if (!open) return
  issued.value = null
  error.value = ''
  email.value = ''
  memberRole.value = 'member'
  accountRole.value = DEFAULT_ROLE
  void load()
}, { immediate: true })

async function submit() {
  if (!organisationId.value || !email.value.trim()) return
  submitting.value = true
  error.value = ''
  try {
    const res = await $fetch<IssuedInvitation>(`/api/organizations/${encodeURIComponent(organisationId.value)}/invitations`, {
      method: 'POST',
      body: { email: email.value.trim(), role: memberRole.value, userRole: accountRole.value }
    })
    issued.value = res
    emit('invited', res)
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'The invitation could not be created.')
  } finally {
    submitting.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogScrollContent class="sm:max-w-lg">
      <div class="contents" data-testid="invite-user-dialog">
        <DialogHeader>
          <DialogTitle>Invite a user</DialogTitle>
          <DialogDescription>
            Accounts are created by invitation only. You get a one-time link to hand over; Heimdall does not send e-mail.
          </DialogDescription>
        </DialogHeader>

        <template v-if="issued">
          <InvitationLinkNotice :email="issued.invitation.email" :token="issued.token" :expires-at="issued.invitation.expiresAt" />
          <DialogFooter>
            <Button type="button" variant="outline" size="sm" @click="issued = null">Invite another</Button>
            <Button type="button" size="sm" @click="emit('update:open', false)">Done</Button>
          </DialogFooter>
        </template>

        <p v-else-if="loading" class="text-sm text-muted-foreground" role="status">Loading the organisations…</p>
        <p v-else-if="loadError" class="text-sm text-rose-700 dark:text-rose-300" role="alert">{{ loadError }}</p>
        <p v-else-if="!organisations.length" class="text-sm text-muted-foreground" data-testid="invite-user-no-organisation">
          There is no organisation you can invite into. Invitations are issued by managers of an organisation and by platform administrators; create an organisation first.
        </p>

        <form v-else class="space-y-4" @submit.prevent="submit">
          <div class="space-y-1.5">
            <label for="invite-user-organisation" class="text-xs font-medium text-foreground">Organisation</label>
            <SearchableSelect id="invite-user-organisation" v-model="organisationId" :options="organisationOptions" placeholder="Choose the organisation…" data-testid="invite-user-organisation" />
          </div>
          <div class="space-y-1.5">
            <label for="invite-user-email" class="text-xs font-medium text-foreground">E-mail address</label>
            <Input id="invite-user-email" v-model="email" type="email" required placeholder="colleague@plant.org" class="h-9 text-sm bg-background" data-testid="invite-user-email" />
            <p class="text-xs text-muted-foreground">Only this address can use the link.</p>
          </div>
          <div class="space-y-1.5">
            <p id="invite-user-member-role" class="text-xs font-medium text-foreground">Role in the organisation</p>
            <SegmentedControl v-model="memberRole" :options="MEMBER_ROLE_OPTIONS" aria-label="Role in the organisation" />
          </div>
          <div class="space-y-1.5">
            <label for="invite-user-account-role" class="text-xs font-medium text-foreground">Account role</label>
            <SearchableSelect v-if="accountRoleOptions.length > 1" id="invite-user-account-role" v-model="accountRole" :options="accountRoleOptions" data-testid="invite-user-account-role" />
            <p v-else class="text-[13px] text-foreground">{{ roleLabel(DEFAULT_ROLE) }}</p>
            <p class="text-xs text-muted-foreground">
              <template v-if="accountRoleOptions.length > 1">The account is created with this role and no other. You can offer the roles you may assign.</template>
              <template v-else>The account starts as {{ roleLabel(DEFAULT_ROLE) }}; a user administrator assigns another role afterwards.</template>
            </p>
          </div>
          <p v-if="error" class="text-[13px] text-rose-700 dark:text-rose-300" role="alert" data-testid="invite-user-error">{{ error }}</p>
          <DialogFooter>
            <Button type="button" variant="ghost" size="sm" @click="emit('update:open', false)">Cancel</Button>
            <Button type="submit" size="sm" :disabled="submitting || !organisationId || !email.trim()" data-testid="invite-user-submit">{{ submitting ? 'Creating…' : 'Create invitation link' }}</Button>
          </DialogFooter>
        </form>
      </div>
    </DialogScrollContent>
  </Dialog>
</template>
