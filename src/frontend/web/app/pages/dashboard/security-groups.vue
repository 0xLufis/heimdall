<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { formatDateTime } from '~/utils/dateFormat'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { ref, computed, defineAsyncComponent } from 'vue'
import PageState from '~/components/common/PageState.vue'
import { usePageAccess } from '~/composables/usePageAccess'
import { Button } from '@/components/ui/button'
import RbacButton from '@/components/common/RbacButton.vue'
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Badge } from '@/components/ui/badge'
import { RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import { useOrganizationNames } from '~/composables/useOrganizationNames'
import {
  ShieldCheckIcon,
  PlusIcon,
  Trash2Icon,
  RefreshCwIcon,
  CheckCircle2Icon,
  AlertCircleIcon,
  ServerIcon,
  CopyIcon,
  CheckIcon,
  TicketIcon,
  ChevronRightIcon,
  ChevronDownIcon,
  MoreHorizontalIcon,
  FolderIcon,
  FolderOpenIcon
} from 'lucide-vue-next'
import {
  DropdownMenu,
  DropdownMenuTrigger,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuLabel
} from '@/components/ui/dropdown-menu'
import { toast } from 'vue-sonner'
import {
  DIRECTORY_MAPPING_PLATFORM_ONLY_REASON,
  isDirectoryMappingReadOnly,
  isPlatformAdminRole,
  mappableDirectoryRoles,
  roleLabel
} from '~/utils/roles'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import { isGlobalOuApprovalReadOnly } from '~/utils/pki'
import { listItemContext } from '~/utils/contextMenuActions'
import type { ContextMenuCommand } from '~/types/contextMenu'
import type { SecurityGroupMapping } from '~/types/securityGroups'
import AutomationApiKeysPanel from '~/components/admin/AutomationApiKeysPanel.vue'
import SkeletonTableRows from '~/components/skeletons/SkeletonTableRows.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import type ClaimsEvaluationSandboxComponent from '~/components/admin/ClaimsEvaluationSandbox.vue'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'

definePageMeta({
  layout: 'shadcn-dashboard'
})

const { enableSimulation } = useFeatureFlags()
// Dev builds only (`__HEIMDALL_DEV__`, shown with the simulation flag): a production build drops the sandbox.
const ClaimsEvaluationSandbox = __HEIMDALL_DEV__
  ? defineAsyncComponent(() => import('~/components/admin/ClaimsEvaluationSandbox.vue'))
  : null
const claimsSandbox = ref<InstanceType<typeof ClaimsEvaluationSandboxComponent> | null>(null)
const mappings = ref<SecurityGroupMapping[]>([])
const loading = ref(false)
const error = ref('')
const successMsg = ref('')

interface SsoStatus {
  enabled: boolean
  provider: string
  providerName: string
  tenantId: string
  isConfigured: boolean
  allowMockSimulation: boolean
}
const ssoStatus = ref<SsoStatus | null>(null)

async function fetchSsoStatus() {
  try {
    const res = await $fetch<SsoStatus>('/api/auth/sso/status')
    ssoStatus.value = res
  } catch {
    ssoStatus.value = {
      enabled: true,
      provider: 'microsoft',
      providerName: 'Microsoft Entra ID (Azure SSO)',
      tenantId: '00000000-de70-4e1d-8000-00000000c0de',
      isConfigured: false,
      allowMockSimulation: true
    }
  }
}

// Form state for new mapping
const isCreating = ref(false)
const newIdp = ref('EntraID')
const newGroupId = ref('')
const newDisplayName = ref('')
const newMappedRole = ref('engineer')
const newOrgId = ref('')

const { isItAdmin, isSystemAdmin, userRole } = useAuthSession()
const canApproveOus = computed(() => isItAdmin.value || isSystemAdmin.value)
/** A global OU approval (platform administrators) is read-only for tenants; they see it, not change it. */
const ouReadOnly = (ou: AdOuItem) => isGlobalOuApprovalReadOnly(ou, isPlatformAdminRole(userRole.value))

/** A host discovered under an OU by the directory scan. */
interface AdCandidateHost {
  hostname: string
  name?: string
  ipAddress?: string
  macAddress?: string
  osVersion?: string
  machineIdentifier?: string
  alreadyImported?: boolean
}

interface AdOuItem {
  ouPath: string
  name: string
  vlanId: number
  vlanName: string
  subnet: string
  location?: string
  purpose?: string
  machineType?: string
  hostCount: number
  accessLevel?: 'read_write' | 'read_only' | 'unapproved'
  isApproved?: boolean
  approvedBy?: string
  approvedAt?: string
  approvalNotes?: string
  /** Organisation of the approval that applies: the caller's own, null for a global one (or none). */
  organizationId?: string | null
  /** Hosts the directory scan found under this OU (GET /api/v1/activedirectory/ous). */
  candidateHosts?: AdCandidateHost[]
}

const ousList = ref<AdOuItem[]>([])
const loadingOus = ref(false)
const approvingOuPath = ref<string | null>(null)

// OU Folding & Row Expansion State
const isOuCardFolded = ref(false)
const expandedOus = ref<Record<string, boolean>>({})
const copiedOuPath = ref<string | null>(null)

function toggleOuFold(ouPath: string) {
  expandedOus.value[ouPath] = !expandedOus.value[ouPath]
}

const allOusExpanded = computed(() => {
  return ousList.value.length > 0 && ousList.value.every(ou => expandedOus.value[ou.ouPath])
})

function toggleAllOusFold() {
  const targetState = !allOusExpanded.value
  const newMap: Record<string, boolean> = {}
  for (const ou of ousList.value) {
    newMap[ou.ouPath] = targetState
  }
  expandedOus.value = newMap
}

function handleCopyOuPath(ouPath: string) {
  if (typeof navigator !== 'undefined' && navigator.clipboard) {
    navigator.clipboard.writeText(ouPath)
    copiedOuPath.value = ouPath
    setTimeout(() => {
      if (copiedOuPath.value === ouPath) {
        copiedOuPath.value = null
      }
    }, 2000)
  }
}

// A tenant IT administrator maps groups only to roles below IT and engineering administration (backend
// `SecurityGroupMappingRules.PlatformOnlyRoles`); existing mappings to such roles are read-only for them.
const rolesList = computed(() => mappableDirectoryRoles(userRole.value))
const mappingReadOnly = (m: SecurityGroupMapping) => isDirectoryMappingReadOnly(m, userRole.value)
const hasReadOnlyMappings = computed(() => mappings.value.some(mappingReadOnly))

async function fetchOus() {
  loadingOus.value = true
  try {
    const res = await apiV1<AdOuItem[]>('/api/v1/activedirectory/ous')
    ousList.value = res || []
  } catch (e) {
    console.error('Failed to fetch OUs:', e)
  } finally {
    loadingOus.value = false
  }
}

async function handleSetOuGovernance(ouPath: string, level: 'read_write' | 'read_only' | 'unapproved') {
  approvingOuPath.value = ouPath
  error.value = ''
  successMsg.value = ''
  try {
    await apiV1('/api/v1/activedirectory/ous/approve', {
      method: 'POST',
      body: {
        ouPath,
        accessLevel: level,
        notes: `Updated by IT Admin (${level})`
      }
    })
    successMsg.value = `OU '${ouPath}' governance set to '${level}'.`
    await fetchOus()
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'Failed to update OU governance')
  } finally {
    approvingOuPath.value = null
  }
}

async function fetchMappings() {
  loading.value = true
  error.value = ''
  try {
    // Stored in the backend (SecurityGroupMappingController); no local or invented fallback.
    const res = await apiV1<SecurityGroupMapping[]>('SecurityGroupMapping')
    mappings.value = res || []
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || 'Security group mappings could not be loaded from the backend.'
  } finally {
    loading.value = false
  }
}

async function createMapping() {
  if (!newGroupId.value || !newDisplayName.value) {
    error.value = 'Group Identifier and Display Name are required.'
    return
  }
  loading.value = true
  error.value = ''
  try {
    // The backend records the signed-in administrator as requester and approver.
    await apiV1('SecurityGroupMapping', {
      method: 'POST',
      body: {
        identityProvider: newIdp.value,
        groupIdentifier: newGroupId.value.trim(),
        displayName: newDisplayName.value.trim(),
        mappedRole: newMappedRole.value,
        organizationId: newOrgId.value || null,
        isEnabled: true
      }
    })
    successMsg.value = 'Security group mapping saved successfully.'
    isCreating.value = false
    newGroupId.value = ''
    newDisplayName.value = ''
    newOrgId.value = ''
    await fetchMappings()
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'Failed to save security group mapping.')
  } finally {
    loading.value = false
  }
}

async function toggleMapping(mapping: SecurityGroupMapping) {
  if (mappingReadOnly(mapping)) return
  error.value = ''
  try {
    await apiV1(`SecurityGroupMapping/${encodeURIComponent(mapping.id)}`, {
      method: 'PUT',
      body: {
        ...mapping,
        isEnabled: !mapping.isEnabled
      }
    })
    mapping.isEnabled = !mapping.isEnabled
  } catch (caught) {
    // The state stays as stored; say why the server refused.
    error.value = fetchErrorMessage(caught, 'Failed to change the mapping.')
  }
}

function copyText(text: string) {
  if (typeof navigator !== 'undefined' && navigator.clipboard) navigator.clipboard.writeText(text)
}

/** Right-click menu of a mapping row. */
function mappingContext(m: SecurityGroupMapping) {
  const copy: ContextMenuCommand = { id: 'copy-group', label: 'Copy Group Identifier', icon: 'copy', run: () => copyText(m.groupIdentifier) }
  if (mappingReadOnly(m)) return listItemContext('Security group', { id: m.id, name: m.displayName, code: m.groupIdentifier }, [copy])
  return listItemContext('Security group', { id: m.id, name: m.displayName, code: m.groupIdentifier }, [
    { id: 'toggle', label: m.isEnabled ? 'Disable Mapping' : 'Enable Mapping', icon: 'toggle', run: () => toggleMapping(m) },
    copy,
    { id: 'delete', label: 'Remove Mapping', icon: 'delete', danger: true, run: () => deleteMapping(m.id) }
  ])
}

async function deleteMapping(id: string) {
  try {
    await apiV1(`SecurityGroupMapping/${encodeURIComponent(id)}`, {
      method: 'DELETE'
    })
    mappings.value = mappings.value.filter(m => m.id !== id)
    toast.success('Security group mapping removed')
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'Failed to delete mapping.')
    toast.error(error.value)
  }
}

// Suggestions for the target organisation: the organisations that exist (a new name is still
// auto-provisioned). It used to suggest four invented plant organisations.
const { names: organizationNames } = useOrganizationNames()
const standardOrganizations = computed(() => [...new Set(Object.values(organizationNames.value))].sort())

// Both tables show skeleton rows in the server render and until their first load settles (also on
// failure, so the error and the empty rows still show); Refresh keeps the rows with a spinning icon.
const { showSkeleton: mappingsFirstLoad, track: trackMappingsLoad } = useInitialLoad(() => mappings.value.length > 0)
const { showSkeleton: ousFirstLoad, track: trackOusLoad } = useInitialLoad(() => ousList.value.length > 0)

// Directory group mappings and OU approvals are IT administration. Other roles get a notice instead
// of a page whose requests answer 403; the first load waits for that decision.
const { denied: accessDenied } = usePageAccess(canApproveOus, () => {
  trackMappingsLoad(fetchMappings())
  trackOusLoad(fetchOus())
  fetchSsoStatus()
})
</script>

<template>
  <PageState
    v-if="accessDenied"
    kind="forbidden"
    entity="page"
    message="Security groups and directory approvals are for IT administrators."
    back-to="/dashboard"
    back-label="Back to the dashboard"
    data-testid="security-groups-forbidden"
  />
  <div v-else class="space-y-6">
    <!-- Header -->
    <div class="flex flex-col md:flex-row md:items-center justify-between gap-4">
      <div>
        <h1 class="text-2xl font-bold tracking-tight flex items-center gap-2">
          <ShieldCheckIcon class="h-7 w-7 text-primary" />
          Security Groups
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          Directory groups mapped to Heimdall roles and tenant boundaries.
        </p>
      </div>

      <div class="flex items-center gap-2">
        <Button variant="outline" size="sm" @click="fetchMappings" :disabled="loading">
          <RefreshCwIcon class="h-4 w-4 mr-2" :class="{ 'animate-spin': loading }" />
          Refresh
        </Button>
        <RbacButton
          size="sm"
          :has-permission="canApproveOus"
          :tooltip="RBAC_TOOLTIPS.IT_ADMIN"
          @click="isCreating = !isCreating"
        >
          <PlusIcon class="h-4 w-4 mr-2" />
          Add Group Mapping
        </RbacButton>
      </div>
    </div>

    <!-- Microsoft Entra ID (Azure SSO) Integration Banner -->
    <Card class="border-sky-500/30 bg-sky-500/5 dark:bg-sky-950/20">
      <CardContent class="p-4 flex flex-col md:flex-row items-start md:items-center justify-between gap-4">
        <div class="flex items-center gap-3.5">
          <div class="p-2 rounded-lg bg-background border border-border shrink-0">
            <svg class="size-6" viewBox="0 0 21 21" fill="none" xmlns="http://www.w3.org/2000/svg">
              <rect x="1" y="1" width="9" height="9" fill="#F25022" />
              <rect x="11" y="1" width="9" height="9" fill="#7FBA00" />
              <rect x="1" y="11" width="9" height="9" fill="#00A4EF" />
              <rect x="11" y="11" width="9" height="9" fill="#FFB900" />
            </svg>
          </div>
          <div>
            <div class="flex items-center gap-2">
              <span class="text-sm font-bold text-foreground">Microsoft Entra ID (Azure SSO) Identity Provider</span>
              <Badge
                :variant="ssoStatus?.isConfigured ? 'default' : 'outline'"
                class="text-2xs font-mono"
                :class="ssoStatus?.isConfigured ? 'bg-emerald-600 text-white' : 'border-sky-500/40 text-sky-400 bg-sky-500/10'"
              >
                {{ ssoStatus?.isConfigured ? 'Cloud SSO Active' : 'Dev Sandbox Active' }}
              </Badge>
            </div>
            <div class="text-xs text-muted-foreground mt-1 flex flex-wrap items-center gap-x-3 gap-y-1">
              <span>Tenant: <code class="font-mono text-2xs text-foreground font-semibold">{{ ssoStatus?.tenantId || '00000000-de70-4e1d-8000-00000000c0de' }}</code></span>
              <span>•</span>
              <span>Transformer: <span class="text-emerald-500 font-medium">DynamicSecurityGroupClaimsTransformer</span></span>
              <span>•</span>
              <span>Scopes: <code class="font-mono text-2xs">openid, profile, email, User.Read</code></span>
            </div>
          </div>
        </div>

        <div class="flex items-center gap-2 self-end md:self-center shrink-0">
          <Button
            variant="outline"
            size="sm"
            class="text-xs h-8"
            @click="claimsSandbox?.applyPreset('Sally Vance (Lead Controls)')"
          >
            Test Entra ID Claim
          </Button>
        </div>
      </CardContent>
    </Card>

    <!-- Alert Notices -->
    <div v-if="error" class="p-4 rounded-lg bg-destructive/15 text-destructive text-sm flex items-center gap-2 border border-destructive/30">
      <AlertCircleIcon class="h-4 w-4 shrink-0" />
      <span>{{ error }}</span>
    </div>
    <div v-if="successMsg" class="p-4 rounded-lg bg-emerald-500/15 text-emerald-600 dark:text-emerald-400 text-sm flex items-center gap-2 border border-emerald-500/30">
      <CheckCircle2Icon class="h-4 w-4 shrink-0" />
      <span>{{ successMsg }}</span>
    </div>

    <!-- Add Mapping Card -->
    <Card v-if="isCreating" class="border-primary/40 bg-card/60">
      <CardHeader>
        <CardTitle class="text-lg">Create New Security Group Mapping</CardTitle>
        <CardDescription>
          Specify the provider ID, group Object ID / Distinguished Name, and target Heimdall role.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="grid grid-cols-1 md:grid-cols-3 gap-4">
          <div>
            <label class="text-xs font-semibold text-muted-foreground">Identity Provider</label>
            <NativeSelect
              v-model="newIdp"
              aria-label="Identity Provider"
              size="md"
              block
              wrapper-class="mt-1"
            >
              <option value="EntraID">Microsoft Entra ID (Azure AD)</option>
              <option value="ActiveDirectory">On-Prem Active Directory / LDAP</option>
              <option value="OIDC">Generic OpenID Connect</option>
            </NativeSelect>
          </div>

          <div class="md:col-span-2">
            <label class="text-xs font-semibold text-muted-foreground">Group Identifier (Object ID / DN / SID)</label>
            <Input aria-label="Group Identifier (Object ID / DN / SID)" v-model="newGroupId" placeholder="e.g. 9a2f1c8e-3d4b-4f5a-8b1c-7e6d5a4f3b2c or CN=OT-Admins..." class="mt-1" />
          </div>
        </div>

        <div class="grid grid-cols-1 md:grid-cols-3 gap-4">
          <div>
            <label class="text-xs font-semibold text-muted-foreground">Display Name</label>
            <Input aria-label="Display Name" v-model="newDisplayName" placeholder="e.g. OT Plant Controls Engineers" class="mt-1" />
          </div>

          <div>
            <label class="text-xs font-semibold text-muted-foreground">Mapped Heimdall Role</label>
            <SearchableSelect
              v-model="newMappedRole"
              aria-label="Mapped Heimdall Role"
              :options="rolesList.map(r => ({ id: r, label: roleLabel(r) }))"
              class="mt-1"
            />
          </div>

          <div>
            <label class="text-xs font-semibold text-muted-foreground">Target Organization (Auto-Provisioned)</label>
            <input aria-label="Target Organization (Auto-Provisioned)"
                   v-model="newOrgId"
                   list="standard-orgs"
                   placeholder="Organisation name"
                   class="mt-1 flex h-9 w-full rounded-md border border-input bg-background px-3 py-1 text-sm transition-colors focus-visible:outline-none focus-visible:ring-1 focus-visible:ring-ring"
            />
            <datalist id="standard-orgs">
              <option v-for="org in standardOrganizations" :key="org" :value="org" />
            </datalist>
          </div>
        </div>

        <div class="flex justify-end gap-2 pt-2">
          <Button variant="ghost" size="sm" @click="isCreating = false">Cancel</Button>
          <Button size="sm" @click="createMapping" :disabled="loading">Save Mapping</Button>
        </div>
      </CardContent>
    </Card>

    <!-- Mappings Table -->
    <Card>
      <CardHeader>
        <CardTitle class="text-base flex items-center justify-between">
          <span>Configured Directory Group Mappings ({{ mappings.length }})</span>
          <Badge variant="outline" class="text-xs">Dynamic Claims Transform Active</Badge>
        </CardTitle>
      </CardHeader>
      <CardContent class="p-0">
        <ReadOnlyNotice v-if="hasReadOnlyMappings" class="m-4" :message="DIRECTORY_MAPPING_PLATFORM_ONLY_REASON" />
        <div class="overflow-x-auto">
          <table class="w-full text-sm text-left">
            <thead class="bg-muted/50 text-muted-foreground text-xs border-b border-border">
              <tr>
                <th class="px-4 py-3">Group Name & Provider</th>
                <th class="px-4 py-3">Group Identifier (GUID / DN)</th>
                <th class="px-4 py-3">Mapped Role</th>
                <th class="px-4 py-3">Tenant / Floor</th>
                <th class="px-4 py-3">Status</th>
                <th class="px-4 py-3 text-right">Actions</th>
              </tr>
            </thead>
            <tbody class="divide-y divide-border" :aria-busy="mappingsFirstLoad">
              <SkeletonTableRows v-if="mappingsFirstLoad" :rows="4" :columns="6" />
              <tr v-for="m in mappings" :key="m.id" v-ctx="mappingContext(m)" class="hover:bg-muted/30 transition-colors">
                <td class="px-4 py-3">
                  <div class="font-medium text-foreground flex items-center gap-1.5 flex-wrap">
                    <span>{{ m.displayName }}</span>
                    <Badge
                      v-if="m.sourceTicketId"
                      variant="outline"
                      class="text-2xs font-mono border-sky-500/40 text-sky-500 bg-sky-500/10 flex items-center gap-1 px-1.5 py-0 h-4"
                      :title="`Automated via ${m.sourceSystem || 'Ticketing'}: ${m.sourceTicketId}`"
                    >
                      <TicketIcon class="size-2.5" />
                      {{ m.sourceTicketId }}
                    </Badge>
                  </div>
                  <div class="text-xs text-muted-foreground flex flex-wrap items-center gap-x-2 gap-y-0.5 mt-0.5">
                    <span class="flex items-center gap-1">
                      <ServerIcon class="h-3 w-3" />
                      {{ m.identityProvider }}
                    </span>
                    <span v-if="m.sourceSystem" class="text-2xs text-muted-foreground/80">• {{ m.sourceSystem }}</span>
                    <span v-if="m.requestedBy" class="text-2xs text-muted-foreground/80">• By: {{ m.requestedBy }}</span>
                  </div>
                </td>

                <td class="px-4 py-3 font-mono text-xs text-muted-foreground truncate max-w-[280px]">
                  {{ m.groupIdentifier }}
                </td>
                <td class="px-4 py-3">
                  <Badge
                    :variant="m.mappedRole.includes('admin') ? 'destructive' : m.mappedRole.includes('engineer') ? 'default' : 'secondary'"
                    class="capitalize"
                  >
                    {{ roleLabel(m.mappedRole) }}
                  </Badge>
                </td>
                <td class="px-4 py-3 text-xs text-muted-foreground">
                  {{ m.organizationId || 'Global (All Floors)' }}
                </td>
                <td class="px-4 py-3">
                  <button
                    @click="toggleMapping(m)"
                    :disabled="mappingReadOnly(m)"
                    :title="mappingReadOnly(m) ? DIRECTORY_MAPPING_PLATFORM_ONLY_REASON : undefined"
                    class="inline-flex items-center gap-1.5 px-2.5 py-0.5 rounded-full text-xs font-medium cursor-pointer transition-colors disabled:cursor-not-allowed disabled:opacity-70"
                    :class="m.isEnabled ? 'bg-emerald-500/15 text-emerald-600 dark:text-emerald-400' : 'bg-muted text-muted-foreground'"
                  >
                    <span class="h-1.5 w-1.5 rounded-full" :class="m.isEnabled ? 'bg-emerald-500' : 'bg-muted-foreground'" />
                    {{ m.isEnabled ? 'Active' : 'Disabled' }}
                  </button>
                </td>
                <td class="px-4 py-3 text-right">
                  <RbacButton
                    :has-permission="canApproveOus && !mappingReadOnly(m)"
                    :tooltip="mappingReadOnly(m) ? DIRECTORY_MAPPING_PLATFORM_ONLY_REASON : RBAC_TOOLTIPS.IT_ADMIN"
                    variant="ghost"
                    size="icon"
                    class="h-8 w-8 text-destructive hover:text-destructive"
                    @click="deleteMapping(m.id)"
                  >
                    <Trash2Icon class="h-4 w-4" />
                  </RbacButton>
                </td>
              </tr>
              <tr v-if="mappings.length === 0 && !mappingsFirstLoad">
                <td colspan="6" class="px-4 py-8 text-center text-muted-foreground text-sm">
                  No directory group mappings defined yet. Click "Add Group Mapping" to register Entra ID / AD groups.
                </td>
              </tr>
            </tbody>
          </table>
        </div>
      </CardContent>
    </Card>

    <!-- Active Directory & Entra ID Organizational Unit (OU) Access Governance -->
    <Card class="border-border/80">
      <CardHeader>
        <div class="flex flex-col md:flex-row md:items-center justify-between gap-2">
          <div>
            <CardTitle class="text-base flex items-center gap-2">
              <ServerIcon class="h-5 w-5 text-cyan-500" />
              <span>Active Directory & Entra ID Organizational Unit (OU) Governance</span>
            </CardTitle>
            <CardDescription class="mt-1">
              IT Administrators control and approve OUs for Read/Write ingestion or Read-Only discovery into Heimdall inventory.
            </CardDescription>
          </div>
          <div class="flex items-center gap-2">
            <Badge variant="outline" class="text-xs font-mono text-cyan-400 border-cyan-500/40">
              IT Administrator Authority
            </Badge>
            <Button variant="outline" size="sm" @click="fetchOus" :disabled="loadingOus">
              <RefreshCwIcon class="h-3.5 w-3.5 mr-1.5" :class="{ 'animate-spin': loadingOus }" />
              Sync OUs
            </Button>
            <Button
              variant="ghost"
              size="sm"
              class="h-8 w-8 p-0 text-muted-foreground hover:text-foreground cursor-pointer"
              :title="isOuCardFolded ? 'Expand OU Governance section' : 'Fold OU Governance section'"
              @click="isOuCardFolded = !isOuCardFolded"
            >
              <ChevronDownIcon class="h-4 w-4 transition-transform duration-200" :class="{ '-rotate-90': isOuCardFolded }" />
            </Button>
          </div>
        </div>
      </CardHeader>
      <CardContent v-show="!isOuCardFolded" class="space-y-4">
        <div v-if="!canApproveOus" class="p-3 rounded-lg bg-amber-500/10 border border-amber-500/20 text-amber-400 text-xs flex items-center gap-2">
          <AlertCircleIcon class="h-4 w-4 shrink-0" />
          <span>Restricted Access: Organizational Unit approval actions require IT Administrator (it_admin) or System Administrator (system_admin) privileges.</span>
        </div>

        <div class="overflow-x-auto rounded-md border border-border">
          <table class="w-full text-sm text-left">
            <thead class="bg-muted/50 text-muted-foreground text-xs border-b border-border">
              <tr>
                <th class="w-10 px-3 py-3 text-center">
                  <Button
                    variant="ghost"
                    size="icon"
                    class="h-6 w-6 text-muted-foreground hover:text-foreground cursor-pointer"
                    :title="allOusExpanded ? 'Fold all OUs' : 'Unfold all OUs'"
                    @click="toggleAllOusFold"
                  >
                    <ChevronRightIcon class="h-3.5 w-3.5 transition-transform duration-200" :class="{ 'rotate-90 text-cyan-400': allOusExpanded }" />
                  </Button>
                </th>
                <th class="px-4 py-3">Discovered OU & Path</th>
                <th class="px-4 py-3">Network & Subnet</th>
                <th class="px-4 py-3 text-center">Discovered Hosts</th>
                <th class="px-4 py-3">Governance Status</th>
                <th class="px-4 py-3">Approval Details</th>
                <th class="px-4 py-3 text-right">IT Approval Action</th>
              </tr>
            </thead>
            <tbody class="divide-y divide-border">
              <template v-for="ou in ousList" :key="ou.ouPath">
                <tr class="hover:bg-muted/30 transition-colors cursor-pointer" @click="toggleOuFold(ou.ouPath)">
                  <!-- Row Fold Toggle -->
                  <td class="px-3 py-3 text-center" @click.stop="toggleOuFold(ou.ouPath)">
                    <Button
                      variant="ghost"
                      size="icon"
                      class="h-6 w-6 text-muted-foreground hover:text-foreground cursor-pointer"
                      :title="expandedOus[ou.ouPath] ? 'Fold OU details' : 'Unfold OU details and candidate hosts'"
                    >
                      <ChevronRightIcon class="h-3.5 w-3.5 transition-transform duration-200" :class="{ 'rotate-90 text-cyan-400': expandedOus[ou.ouPath] }" />
                    </Button>
                  </td>

                  <!-- OU info -->
                  <td class="px-4 py-3">
                    <div class="font-semibold text-foreground text-xs flex items-center gap-1.5">
                      <FolderOpenIcon v-if="expandedOus[ou.ouPath]" class="h-3.5 w-3.5 text-cyan-400 shrink-0" />
                      <FolderIcon v-else class="h-3.5 w-3.5 text-muted-foreground shrink-0" />
                      <span>{{ ou.name || ou.ouPath }}</span>
                    </div>
                    <div class="font-mono text-2xs text-muted-foreground break-all mt-0.5">{{ ou.ouPath }}</div>
                    <div v-if="ou.purpose" class="text-2xs text-muted-foreground mt-0.5">Role: {{ ou.purpose }}</div>
                  </td>

                  <!-- Network & Subnet -->
                  <td class="px-4 py-3">
                    <div class="text-xs font-medium">{{ ou.vlanName }}</div>
                    <div class="font-mono text-2xs text-muted-foreground">{{ ou.subnet }}</div>
                  </td>

                  <!-- Discovered Hosts badge (click toggles fold) -->
                  <td class="px-4 py-3 text-center">
                    <Badge
                      variant="secondary"
                      class="font-mono text-xs cursor-pointer hover:bg-secondary/80 select-none gap-1"
                      @click.stop="toggleOuFold(ou.ouPath)"
                      :title="expandedOus[ou.ouPath] ? 'Fold hosts list' : 'Unfold hosts list'"
                    >
                      <span>{{ ou.hostCount }} {{ ou.hostCount === 1 ? 'host' : 'hosts' }}</span>
                      <ChevronDownIcon v-if="expandedOus[ou.ouPath]" class="h-3 w-3 text-cyan-400" />
                      <ChevronRightIcon v-else class="h-3 w-3 text-muted-foreground" />
                    </Badge>
                  </td>

                  <!-- Governance Status -->
                  <td class="px-4 py-3">
                    <Badge
                      v-if="ou.accessLevel === 'read_write' && ou.isApproved"
                      variant="outline"
                      class="bg-emerald-500/15 text-emerald-400 border-emerald-500/40 text-2xs font-bold"
                    >
                      Read / Write Approved
                    </Badge>
                    <Badge
                      v-else-if="ou.accessLevel === 'read_only' && ou.isApproved"
                      variant="outline"
                      class="bg-amber-500/15 text-amber-400 border-amber-500/40 text-2xs font-bold"
                    >
                      Read-Only (Discovery)
                    </Badge>
                    <Badge
                      v-else
                      variant="outline"
                      class="bg-rose-500/15 text-rose-400 border-rose-500/40 text-2xs font-bold"
                    >
                      Unapproved / Blocked
                    </Badge>
                    <Badge
                      v-if="ou.isApproved && !ou.organizationId"
                      variant="outline"
                      class="ml-1 text-2xs"
                      data-testid="ou-approval-global"
                      title="Global approval: applies to every organisation without its own; platform administrators maintain it"
                    >
                      Global
                    </Badge>
                  </td>

                  <!-- Approval Details -->
                  <td class="px-4 py-3 text-xs text-muted-foreground">
                    <div v-if="ou.isApproved">
                      <div>By: <span class="font-semibold text-foreground">{{ ou.approvedBy || 'it_admin' }}</span></div>
                      <div v-if="ou.approvedAt" class="text-2xs">{{ formatDateTime(ou.approvedAt) }}</div>
                    </div>
                    <div v-else class="italic text-2xs">Pending IT Approval</div>
                  </td>

                  <!-- IT Approval Action: Contextual primary button + Folded Actions Dropdown -->
                  <td class="px-4 py-3 text-right" @click.stop>
                    <div class="inline-flex items-center gap-1.5 justify-end">
                      <span
                        v-if="ouReadOnly(ou)"
                        class="text-2xs text-muted-foreground italic"
                        data-testid="ou-approval-readonly"
                        title="Set by a platform administrator for every organisation; read-only here"
                      >
                        Global (read-only)
                      </span>
                      <!-- Contextual primary action: only rendered when valid/not already in that state -->
                      <RbacButton
                        v-else-if="!(ou.accessLevel === 'read_write' && ou.isApproved)"
                        size="sm"
                        variant="outline"
                        class="h-7 text-2xs hover:bg-emerald-500/20 hover:text-emerald-400 hover:border-emerald-500/50"
                        :has-permission="canApproveOus"
                        :tooltip="RBAC_TOOLTIPS.IT_ADMIN"
                        :disabled="approvingOuPath === ou.ouPath"
                        @click="handleSetOuGovernance(ou.ouPath, 'read_write')"
                      >
                        <CheckCircle2Icon class="h-3.5 w-3.5 mr-1 text-emerald-400" />
                        {{ ou.accessLevel === 'read_only' && ou.isApproved ? 'Upgrade R/W' : 'Approve R/W' }}
                      </RbacButton>

                      <RbacButton
                        v-else-if="ou.accessLevel === 'read_write' && ou.isApproved"
                        size="sm"
                        variant="outline"
                        class="h-7 text-2xs hover:bg-amber-500/20 hover:text-amber-400 hover:border-amber-500/50"
                        :has-permission="canApproveOus"
                        :tooltip="RBAC_TOOLTIPS.IT_ADMIN"
                        :disabled="approvingOuPath === ou.ouPath"
                        @click="handleSetOuGovernance(ou.ouPath, 'read_only')"
                      >
                        Downgrade R/O
                      </RbacButton>

                      <!-- Folded Dropdown Menu for secondary/all actions -->
                      <DropdownMenu>
                        <DropdownMenuTrigger as-child>
                          <Button
                            variant="ghost"
                            size="icon"
                            class="h-7 w-7 text-muted-foreground hover:text-foreground cursor-pointer"
                            title="More OU Governance Actions"
                          >
                            <MoreHorizontalIcon class="h-4 w-4" />
                          </Button>
                        </DropdownMenuTrigger>
                        <DropdownMenuContent align="end" class="w-54">
                          <DropdownMenuLabel class="text-xs text-muted-foreground">OU Governance</DropdownMenuLabel>

                          <DropdownMenuItem
                            v-if="!ouReadOnly(ou) && !(ou.accessLevel === 'read_write' && ou.isApproved)"
                            :disabled="!canApproveOus || approvingOuPath === ou.ouPath"
                            @click="handleSetOuGovernance(ou.ouPath, 'read_write')"
                            class="cursor-pointer"
                          >
                            <CheckCircle2Icon class="h-3.5 w-3.5 mr-2 text-emerald-400" />
                            <span>{{ ou.accessLevel === 'read_only' && ou.isApproved ? 'Upgrade to Read/Write' : 'Approve Read/Write' }}</span>
                          </DropdownMenuItem>

                          <DropdownMenuItem
                            v-if="!ouReadOnly(ou) && !(ou.accessLevel === 'read_only' && ou.isApproved)"
                            :disabled="!canApproveOus || approvingOuPath === ou.ouPath"
                            @click="handleSetOuGovernance(ou.ouPath, 'read_only')"
                            class="cursor-pointer"
                          >
                            <ServerIcon class="h-3.5 w-3.5 mr-2 text-amber-400" />
                            <span>{{ ou.accessLevel === 'read_write' && ou.isApproved ? 'Downgrade to Read-Only' : 'Approve Read-Only' }}</span>
                          </DropdownMenuItem>

                          <DropdownMenuItem
                            v-if="ou.isApproved && !ouReadOnly(ou)"
                            :disabled="!canApproveOus || approvingOuPath === ou.ouPath"
                            @click="handleSetOuGovernance(ou.ouPath, 'unapproved')"
                            class="cursor-pointer text-destructive focus:text-destructive"
                          >
                            <AlertCircleIcon class="h-3.5 w-3.5 mr-2" />
                            <span>Revoke / Block Ingestion</span>
                          </DropdownMenuItem>

                          <DropdownMenuSeparator />

                          <DropdownMenuItem
                            @click="toggleOuFold(ou.ouPath)"
                            class="cursor-pointer"
                          >
                            <FolderOpenIcon v-if="!expandedOus[ou.ouPath]" class="h-3.5 w-3.5 mr-2 text-cyan-400" />
                            <FolderIcon v-else class="h-3.5 w-3.5 mr-2 text-muted-foreground" />
                            <span>{{ expandedOus[ou.ouPath] ? 'Fold Host Details' : 'Unfold Host Details' }}</span>
                          </DropdownMenuItem>

                          <DropdownMenuItem
                            @click="handleCopyOuPath(ou.ouPath)"
                            class="cursor-pointer"
                          >
                            <CheckIcon v-if="copiedOuPath === ou.ouPath" class="h-3.5 w-3.5 mr-2 text-emerald-400" />
                            <CopyIcon v-else class="h-3.5 w-3.5 mr-2 text-muted-foreground" />
                            <span>{{ copiedOuPath === ou.ouPath ? 'Copied Path!' : 'Copy OU Path' }}</span>
                          </DropdownMenuItem>
                        </DropdownMenuContent>
                      </DropdownMenu>
                    </div>
                  </td>
                </tr>

                <!-- Folded Sub-Row: Discovered Candidate Hosts -->
                <tr v-if="expandedOus[ou.ouPath]" class="bg-muted/15 border-b border-border/80">
                  <td colspan="7" class="p-4 pl-12 bg-muted/20">
                    <div class="space-y-3">
                      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-2 text-xs">
                        <div class="flex items-center gap-2">
                          <ServerIcon class="h-4 w-4 text-cyan-400" />
                          <span class="font-semibold text-foreground">Discovered Hosts in {{ ou.name || ou.ouPath }}</span>
                          <Badge variant="outline" class="font-mono text-2xs">
                            {{ ou.candidateHosts?.length || 0 }} {{ (ou.candidateHosts?.length === 1) ? 'host' : 'hosts' }}
                          </Badge>
                        </div>
                        <div class="flex items-center gap-3 font-mono text-2xs text-muted-foreground">
                          <span>Subnet: <strong class="text-foreground">{{ ou.subnet }}</strong></span>
                          <span>VLAN: <strong class="text-foreground">{{ ou.vlanName }}</strong> (ID: {{ ou.vlanId }})</span>
                          <span v-if="ou.location">Location: <strong class="text-foreground">{{ ou.location }}</strong></span>
                        </div>
                      </div>

                      <div v-if="ou.candidateHosts && ou.candidateHosts.length > 0" class="overflow-x-auto rounded-md border border-border/60 bg-card/60">
                        <table class="w-full text-xs text-left">
                          <thead class="bg-muted/50 text-muted-foreground font-mono text-2xs border-b border-border/40">
                            <tr>
                              <th class="px-3 py-2">Hostname</th>
                              <th class="px-3 py-2">IPC / Machine Name</th>
                              <th class="px-3 py-2">IP Address</th>
                              <th class="px-3 py-2">MAC Address</th>
                              <th class="px-3 py-2">Operating System</th>
                              <th class="px-3 py-2">Hardware Identifier</th>
                              <th class="px-3 py-2 text-right">Enrollment</th>
                            </tr>
                          </thead>
                          <tbody class="divide-y divide-border/40 font-mono text-2xs">
                            <tr v-for="host in ou.candidateHosts" :key="host.hostname" class="hover:bg-muted/30 transition-colors">
                              <td class="px-3 py-2 font-semibold text-foreground">{{ host.hostname }}</td>
                              <td class="px-3 py-2 font-sans text-xs text-muted-foreground truncate max-w-[200px]" :title="host.name">{{ host.name }}</td>
                              <td class="px-3 py-2 text-muted-foreground">{{ host.ipAddress }}</td>
                              <td class="px-3 py-2 text-muted-foreground">{{ host.macAddress }}</td>
                              <td class="px-3 py-2 font-sans text-xs text-muted-foreground">{{ host.osVersion }}</td>
                              <td class="px-3 py-2 text-muted-foreground">{{ host.machineIdentifier }}</td>
                              <td class="px-3 py-2 text-right">
                                <Badge :variant="host.alreadyImported ? 'secondary' : 'outline'" class="text-2xs">
                                  {{ host.alreadyImported ? 'Enrolled' : 'Discovered' }}
                                </Badge>
                              </td>
                            </tr>
                          </tbody>
                        </table>
                      </div>
                      <div v-else class="text-xs text-muted-foreground italic py-3 text-center border border-dashed border-border/60 rounded-md">
                        No active candidate IPC hosts detected in this Organizational Unit.
                      </div>
                    </div>
                  </td>
                </tr>
              </template>
              <SkeletonTableRows v-if="ousFirstLoad" :rows="4" :columns="7" />
              <tr v-else-if="ousList.length === 0">
                <td colspan="7" class="px-4 py-8 text-center text-muted-foreground text-sm">
                  <div v-if="loadingOus" class="flex items-center justify-center gap-2">
                    <RefreshCwIcon class="h-4 w-4 animate-spin" />
                    <span>Loading Organizational Units...</span>
                  </div>
                  <span v-else>No Active Directory OUs discovered.</span>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
      </CardContent>
    </Card>

    <!-- Outside IT Automation & External Ticketing System API -->
    <AutomationApiKeysPanel
      v-model:error="error"
      v-model:success-msg="successMsg"
      :can-manage="canApproveOus"
      @mappings-changed="fetchMappings"
    />

    <!-- Interactive Claims Evaluation Sandbox -->
    <ClaimsEvaluationSandbox v-if="ClaimsEvaluationSandbox && enableSimulation" ref="claimsSandbox" />
  </div>
</template>
