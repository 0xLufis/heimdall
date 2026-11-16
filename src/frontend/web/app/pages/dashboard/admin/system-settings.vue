<script setup lang="ts">
import ThrottledReportersPanel from '~/components/admin/ThrottledReportersPanel.vue'
import { NativeSelect } from '~/components/ui/native-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, computed } from 'vue'
import PageState from '~/components/common/PageState.vue'
import { usePageAccess } from '~/composables/usePageAccess'
import { Button } from '@/components/ui/button'
import RbacButton from '@/components/common/RbacButton.vue'
import RbacTooltip from '@/components/common/RbacTooltip.vue'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { masterPolicyPushBody, describeMasterPolicyPush, type MasterPolicyPushScope } from '~/utils/masterPolicyPush'
import { describeAgentCommandError } from '~/utils/agentCommandErrors'
import { fetchErrorMessage } from '~/utils/fetchError'
import { DEFAULT_ADMIN_ROLE_DELEGATION, normalizeAdminRoleDelegation, type AdminRoleDelegation } from '~/utils/adminRoleDelegation'
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Badge } from '@/components/ui/badge'
import AdHostImportModal from '@/components/admin/AdHostImportModal.vue'
import ModularFeaturesManager from '@/components/admin/ModularFeaturesManager.vue'
import CertificatesSettingsTab from '~/components/admin/CertificatesSettingsTab.vue'
import MfaPolicySandbox from '~/components/admin/MfaPolicySandbox.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import {
  SlidersHorizontalIcon,
  KeyIcon,
  CpuIcon,
  NetworkIcon,
  SaveIcon,
  SendIcon,
  RefreshCwIcon,
  CheckCircle2Icon,
  AlertTriangleIcon,
  PlusIcon,
  FolderTreeIcon,
  ShieldCheckIcon,
  ClockIcon,
  SparklesIcon,
  Trash2Icon,
  LayersIcon,
} from 'lucide-vue-next'

definePageMeta({
  layout: 'shadcn-dashboard',
  alias: ['/dashboard/admin']
})

const activeTab = ref<'auth' | 'vlan-ad-import' | 'certificates' | 'integrations' | 'agent-master' | 'modules'>('auth')
const loading = ref(false)
const saving = ref(false)
/** System administrators only: push the master policy to every organisation's agents. */
const policyPushAllOrganizations = ref(false)
const message = ref('')
const error = ref('')
const { isSystemAdmin, setAdminRoleDelegation, canAdministerSystem, canManageActiveDirectory } = useRbacPermission()

// Master Fleet Policy
const masterPolicy = ref({
  configSchemaVersion: '1.0.0',
  enforceHardwareBinding: true,
  spoolEncryptionMode: 'AES_256_GCM',
  telemetryPayloadEncryption: false,
  allowRemoteExecution: true,
  piiScrubberStrictLevel: 'Strict',
  maxNetworkEgressBytesPerSec: 1048576,
  deltaEvaluationAlgorithm: 'xxHash64',
  deadbandTolerancePercentage: 1.0,
  maxSpoolDiskMb: 500,
  maxMemoryMb: 512,
  heartbeatIntervalSeconds: 10,
})

// General Auth Policy
const authPolicy = ref({
  sessionTtlMinutes: 1440,
  requireMfaForEngineers: true,
  allowAnonymousTelemetryIngestion: true,
  maxFailedLoginAttempts: 5,
})

// Admin Role Delegation (system_admin only). Off unless the backend value is exactly `true`.
const adminRoleDelegation = ref<AdminRoleDelegation>({ ...DEFAULT_ADMIN_ROLE_DELEGATION })

// MFA Policy with Group & Role Thresholds
interface MfaRule {
  id: string
  targetType: 'role' | 'group'
  targetName: string
  forceMfa: boolean
  timeoutThreshold: string
  customDays?: number
  description?: string
}

const mfaPolicy = ref({
  enabled: true,
  defaultThreshold: '7d',
  rules: [
    {
      id: 'rule-sysadmin',
      targetType: 'role' as const,
      targetName: 'SystemAdministrator',
      forceMfa: true,
      timeoutThreshold: 'always',
      description: 'System administrators must always authenticate with MFA on every sign-in',
    },
    {
      id: 'rule-engineer',
      targetType: 'role' as const,
      targetName: 'Engineer',
      forceMfa: true,
      timeoutThreshold: '7d',
      description: 'Engineers must authenticate with MFA once a week (7 days)',
    },
    {
      id: 'rule-technician',
      targetType: 'role' as const,
      targetName: 'Technician',
      forceMfa: true,
      timeoutThreshold: '30d',
      description: 'Technicians must authenticate with MFA once a month (30 days)',
    },
    {
      id: 'rule-maint-leads',
      targetType: 'group' as const,
      targetName: 'Maintenance Leads',
      forceMfa: true,
      timeoutThreshold: '14d',
      description: 'Shift leaders and group leads bi-weekly verification',
    },
  ] as MfaRule[],
})

// Add New MFA Rule Form
const newRuleTargetType = ref<'role' | 'group'>('group')
const newRuleTargetName = ref('')
const newRuleForceMfa = ref(true)
const newRuleThreshold = ref('7d')
const newRuleCustomDays = ref(7)
const newRuleDescription = ref('')

const knownTargetSuggestions = computed(() => {
  if (newRuleTargetType.value === 'role') {
    return ['SystemAdministrator', 'Engineer', 'Technician', 'Viewer', 'Auditor']
  }
  return ['Maintenance Leads', 'Quality Assurance', 'Automation Engineers', 'External Contractors', 'Shift Leaders', 'Plant Operations']
})


// OU certificate auto-enrollment rules (edited on the Certificates tab)
const ouRules = ref<any[]>([])

// Active Directory & VLAN Host Discovery
const adOus = ref<any[]>([])
const adHostModalOpen = ref(false)


// OT Integrations
const integrations = ref({
  opcUaEndpoint: 'opc.tcp://0.0.0.0:4840/Heimdall',
  opcUaSecurityPolicy: 'Basic256Sha256',
  copiaWebhookUrl: '/api/v1/integrations/copia/webhook',
  copiaAutoSyncEnabled: true,
})

async function loadAllData() {
  loading.value = true
  error.value = ''
  message.value = ''

  try {
    // 1. System Settings
    try {
      const res = await $fetch<any[]>('/api/proxy/v1/systemsettings')
      if (res && res.length > 0) {
        for (const item of res) {
          if (item.key === 'AgentMasterTemplate') masterPolicy.value = JSON.parse(item.valueJson)
          else if (item.key === 'AuthPolicy') authPolicy.value = JSON.parse(item.valueJson)
          else if (item.key === 'OpcUaConfig') {
            const opc = JSON.parse(item.valueJson)
            integrations.value.opcUaEndpoint = opc.endpoint || integrations.value.opcUaEndpoint
            integrations.value.opcUaSecurityPolicy = opc.securityPolicy || integrations.value.opcUaSecurityPolicy
          }
        }
      }
    } catch (err) {
      console.warn('[system-settings] system settings unavailable; showing defaults:', err)
    }

    // 2. MFA Policy
    try {
      let mfaRes: any = null
      try {
        mfaRes = await $fetch('/api/proxy/v1/systemsettings/mfa-policy')
      } catch {
        mfaRes = await $fetch('/api/system/mfa-policy')
      }
      if (mfaRes) mfaPolicy.value = mfaRes
    } catch (err) {
      console.warn('[system-settings] MFA policy unavailable; showing defaults:', err)
    }

    // 3. Active Directory OUs
    try {
      let ousRes: any = null
      try {
        ousRes = await $fetch('/api/proxy/v1/activedirectory/ous')
      } catch {
        ousRes = await $fetch('/api/activedirectory/ous')
      }
      if (ousRes) adOus.value = ousRes
    } catch (err) {
      console.warn('[system-settings] Active Directory OUs unavailable:', err)
    }


    // 5. OU Certificate Rules (counted on the AD tab; the Certificates tab lists them)
    try {
      let rulesRes: any = null
      try {
        rulesRes = await $fetch('/api/proxy/v1/certificatemanagement/ou-rules')
      } catch {
        rulesRes = await $fetch('/api/pki/ou-rules')
      }
      if (rulesRes) ouRules.value = rulesRes
    } catch (err) {
      console.warn('[system-settings] OU certificate rules unavailable:', err)
    }

    // 7. Admin Role Delegation
    try {
      // The effective value the BFF enforces and the UI flags use (normalized, off on failure).
      adminRoleDelegation.value = normalizeAdminRoleDelegation(await $fetch('/api/system/admin-role-delegation'))
    } catch (err) {
      console.warn('[system-settings] admin role delegation unavailable; delegation stays off:', err)
    }
  } catch {
    error.value = 'Notice: Operating with cached configuration.'
  } finally {
    loading.value = false
  }
}

async function saveCurrentCategory() {
  saving.value = true
  message.value = ''
  error.value = ''

  try {
    if (activeTab.value === 'agent-master') {
      await $fetch('/api/proxy/v1/systemsettings/AgentMasterTemplate', {
        method: 'PUT',
        body: { valueJson: JSON.stringify(masterPolicy.value) },
      })
      // Then sign and queue it, scoped to the active organisation unless a system administrator
      // explicitly targets every organisation (backend PushMasterPolicyDto).
      const scope: MasterPolicyPushScope = isSystemAdmin.value && policyPushAllOrganizations.value
        ? { kind: 'all-organizations' }
        : { kind: 'active-organization' }
      try {
        const res = await $fetch<{ dispatchedCount?: number; skippedCount?: number }>('/api/proxy/v1/systemsettings/push-agent-master-policy', {
          method: 'POST',
          body: masterPolicyPushBody(masterPolicy.value, scope),
        })
        message.value = describeMasterPolicyPush(res, scope)
      } catch (pushErr) {
        error.value = describeAgentCommandError(pushErr, 'The master policy was saved but could not be queued for the agents.')
      }
      return
    } else if (activeTab.value === 'auth') {
      // Save global auth policy
      await $fetch('/api/proxy/v1/systemsettings/AuthPolicy', {
        method: 'PUT',
        body: { valueJson: JSON.stringify(authPolicy.value) },
      })
      // Save MFA Policy
      try {
        await $fetch('/api/proxy/v1/systemsettings/mfa-policy', {
          method: 'PUT',
          body: mfaPolicy.value,
        })
      } catch {
        await $fetch('/api/system/mfa-policy', {
          method: 'PUT',
          body: mfaPolicy.value,
        })
      }
      // Save Admin Role Delegation (always both switches, as explicit booleans)
      try {
        await $fetch('/api/proxy/v1/systemsettings/admin-role-delegation', {
          method: 'PUT',
          body: normalizeAdminRoleDelegation(adminRoleDelegation.value),
        })
        setAdminRoleDelegation(adminRoleDelegation.value)
      } catch (err) {
        console.warn('[system-settings] admin role delegation not saved:', err)
      }
    } else if (activeTab.value === 'integrations') {
      await $fetch('/api/proxy/v1/systemsettings/OpcUaConfig', {
        method: 'PUT',
        body: {
          valueJson: JSON.stringify({
            endpoint: integrations.value.opcUaEndpoint,
            securityPolicy: integrations.value.opcUaSecurityPolicy,
          }),
        },
      })
    }
    message.value = 'Configuration successfully persisted.'
  } catch (err) {
    error.value = fetchErrorMessage(err, 'The settings could not be saved.')
  } finally {
    saving.value = false
  }
}

function addMfaRule() {
  if (!newRuleTargetName.value.trim()) return

  const rule: MfaRule = {
    id: `rule-${Date.now()}`,
    targetType: newRuleTargetType.value,
    targetName: newRuleTargetName.value.trim(),
    forceMfa: newRuleForceMfa.value,
    timeoutThreshold: newRuleThreshold.value,
    customDays: newRuleThreshold.value === 'custom' ? newRuleCustomDays.value : undefined,
    description: newRuleDescription.value.trim() || `Enforce MFA for ${newRuleTargetType.value} '${newRuleTargetName.value}'`,
  }

  mfaPolicy.value.rules.push(rule)
  newRuleTargetName.value = ''
  newRuleDescription.value = ''
  saveCurrentCategory()
}

function removeMfaRule(id: string) {
  mfaPolicy.value.rules = mfaPolicy.value.rules.filter(r => r.id !== id)
  saveCurrentCategory()
}



// The tab body is a form skeleton in the server render and until the first load settles: the forms
// start from built-in defaults that the stored settings replace, so they are not shown (or editable)
// before that. Refresh keeps the forms on screen.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()

// System settings belong to system administration (and the directory tab to IT administration).
// Everyone else - the plant director included - gets a notice instead of forms whose every request
// answers 403; the first load waits for that decision.
const mayOpenPage = computed(() => canAdministerSystem.value || canManageActiveDirectory.value)
const { denied: accessDenied } = usePageAccess(mayOpenPage, () => { trackInitialLoad(loadAllData()) })
</script>

<template>
  <PageState
    v-if="accessDenied"
    kind="forbidden"
    entity="page"
    message="System settings are for system and platform administrators. Your role reads and writes plant data, but does not change platform settings."
    back-to="/dashboard"
    back-label="Back to the dashboard"
    data-testid="system-settings-forbidden"
  />
  <div v-else class="space-y-6">
    <!-- Header -->
    <div class="flex flex-col md:flex-row md:items-center justify-between gap-4">
      <div>
        <h1 class="text-2xl font-bold tracking-tight flex items-center gap-2 text-foreground">
          <SlidersHorizontalIcon class="h-7 w-7 text-indigo-600 dark:text-indigo-400" />
          System settings
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          MFA policies, AD host discovery, certificate profiles and agent defaults.
        </p>
      </div>

      <div class="flex items-center gap-2">
        <Button variant="outline" size="sm" @click="loadAllData" :disabled="loading" class="border-border text-foreground hover:bg-muted/50">
          <RefreshCwIcon class="h-4 w-4 mr-2" :class="{ 'animate-spin': loading }" />
          Refresh Configuration
        </Button>
        <RbacButton
          size="sm"
          capability="canAdministerSystem"
          @click="saveCurrentCategory"
          :disabled="saving"
          class="bg-indigo-600 hover:bg-indigo-500 text-white"
        >
          <SaveIcon class="h-4 w-4 mr-2" />
          Save Policy Changes
        </RbacButton>
      </div>
    </div>

    <!-- Alert Notices -->
    <div v-if="error" class="p-4 rounded-lg bg-rose-500/15 text-rose-700 dark:text-rose-300 text-sm flex items-center gap-2 border border-rose-500/30">
      <AlertTriangleIcon class="h-4 w-4 shrink-0" />
      <span>{{ error }}</span>
    </div>
    <div v-if="message" class="p-4 rounded-lg bg-emerald-500/15 text-emerald-700 dark:text-emerald-300 text-sm flex items-center gap-2 border border-emerald-500/30">
      <CheckCircle2Icon class="h-4 w-4 shrink-0" />
      <span>{{ message }}</span>
    </div>

    <!-- Main Navigation Tabs -->
    <div class="flex border-b border-border space-x-6 text-sm font-medium overflow-x-auto pb-1">
      <button 
        @click="activeTab = 'auth'"
        class="pb-3 flex items-center gap-2 transition-colors relative whitespace-nowrap"
        :class="activeTab === 'auth' ? 'text-indigo-600 dark:text-indigo-400 font-semibold border-b-2 border-indigo-600 dark:border-indigo-400' : 'text-muted-foreground hover:text-foreground'"
      >
        <KeyIcon class="h-4 w-4" />
        Authentication & MFA Governance
      </button>

      <button 
        @click="activeTab = 'vlan-ad-import'"
        class="pb-3 flex items-center gap-2 transition-colors relative whitespace-nowrap"
        :class="activeTab === 'vlan-ad-import' ? 'text-cyan-600 dark:text-cyan-400 font-semibold border-b-2 border-cyan-600 dark:border-cyan-400' : 'text-muted-foreground hover:text-foreground'"
      >
        <FolderTreeIcon class="h-4 w-4" />
        Active Directory & Network Segmentation
      </button>

      <button 
        @click="activeTab = 'certificates'"
        class="pb-3 flex items-center gap-2 transition-colors relative whitespace-nowrap"
        :class="activeTab === 'certificates' ? 'text-emerald-600 dark:text-emerald-400 font-semibold border-b-2 border-emerald-600 dark:border-emerald-400' : 'text-muted-foreground hover:text-foreground'"
      >
        <ShieldCheckIcon class="h-4 w-4" />
        Public Key Infrastructure & Certificates
      </button>

      <button 
        @click="activeTab = 'agent-master'"
        class="pb-3 flex items-center gap-2 transition-colors relative whitespace-nowrap"
        :class="activeTab === 'agent-master' ? 'text-muted-foreground font-semibold border-b-2 border-border' : 'text-muted-foreground hover:text-foreground'"
      >
        <CpuIcon class="h-4 w-4" />
        Agent Runtime & Fleet Policy
      </button>

      <button 
        @click="activeTab = 'integrations'"
        class="pb-3 flex items-center gap-2 transition-colors relative whitespace-nowrap"
        :class="activeTab === 'integrations' ? 'text-amber-600 dark:text-amber-400 font-semibold border-b-2 border-amber-600 dark:border-amber-400' : 'text-muted-foreground hover:text-foreground'"
      >
        <NetworkIcon class="h-4 w-4" />
        Industrial Automation & Webhooks
      </button>

      <button 
        @click="activeTab = 'modules'"
        class="pb-3 flex items-center gap-2 transition-colors relative whitespace-nowrap"
        :class="activeTab === 'modules' ? 'text-blue-600 dark:text-blue-400 font-semibold border-b-2 border-blue-600 dark:border-blue-400' : 'text-muted-foreground hover:text-foreground'"
        data-testid="tab-modules"
      >
        <LayersIcon class="h-4 w-4" />
        Modular Feature Governance
      </button>
    </div>

    <SkeletonPage v-if="showSkeleton" variant="form" :header="false" label="Loading system settings..." data-testid="system-settings-skeleton" />
    <template v-else>
    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <!-- TAB 1: MFA Policy & Timeout Governance                            -->
    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <div v-if="activeTab === 'auth'" class="space-y-6">
      <!-- Admin Role Delegation & Pseudo-IT Admin Governance Card (SysAdmin Privileged) -->
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex items-center justify-between">
            <div>
              <CardTitle class="text-base text-foreground flex items-center gap-2">
                <ShieldCheckIcon class="h-5 w-5 text-cyan-600 dark:text-cyan-400" />
                Admin Role Delegation & Inheritance Governance
              </CardTitle>
              <CardDescription class="text-xs text-muted-foreground">
                Configure dynamic administrative privileges and pseudo-role inheritance. System Administrators can delegate IT Site Admin authority to Heimdall platform administrators.
              </CardDescription>
            </div>
            <Badge variant="outline" class="border-cyan-500/40 text-cyan-700 dark:text-cyan-400 text-xs">
              SysAdmin Privileged
            </Badge>
          </div>
        </CardHeader>
        <CardContent class="space-y-4">
          <div class="p-4 rounded-lg bg-muted/40 border border-border flex items-center justify-between gap-4">
            <div>
              <div class="text-sm font-bold text-foreground flex items-center gap-2">
                <span>Heimdall Admins are Pseudo IT-Admins</span>
                <Badge variant="secondary" class="text-2xs bg-cyan-500/15 text-cyan-700 dark:text-cyan-300 border border-cyan-500/30">
                  {{ adminRoleDelegation.heimdallAdminIsPseudoItAdmin ? 'Active' : 'Disabled' }}
                </Badge>
              </div>
              <p class="text-xs text-muted-foreground mt-1">
                When enabled, users with role <code class="text-muted-foreground">heimdall_admin</code> automatically inherit full IT Site Admin privileges (<code class="text-cyan-700 dark:text-cyan-300">it_site_admin</code> / <code class="text-cyan-700 dark:text-cyan-300">it_admin</code>), allowing them to approve/revoke Active Directory & Entra ID OUs for Read/Write host ingestion and govern PKI mTLS root certificate rules.
              </p>
            </div>
            <RbacTooltip :disabled="!isSystemAdmin" :tooltip="RBAC_TOOLTIPS.SYSTEM_ADMIN">
              <input
                type="checkbox"
                :disabled="!isSystemAdmin"
                v-model="adminRoleDelegation.heimdallAdminIsPseudoItAdmin"
                class="h-5 w-5 rounded border-input bg-background text-cyan-600 focus:ring-cyan-500 shrink-0 cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
              />
            </RbacTooltip>
          </div>

          <div class="p-4 rounded-lg bg-muted/40 border border-border flex items-center justify-between gap-4">
            <div>
              <div class="text-sm font-bold text-foreground">
                Engineering Admin Main App User Creation
              </div>
              <p class="text-xs text-muted-foreground mt-1">
                Allows <code class="text-amber-700 dark:text-amber-300">engineering_admin</code> users to create and administer application accounts in <code class="text-foreground font-mono">/dashboard/users</code> (Identity Studio stays reserved to platform administrators). Off by default; enforced by the BFF.
              </p>
            </div>
            <RbacTooltip :disabled="!isSystemAdmin" :tooltip="RBAC_TOOLTIPS.SYSTEM_ADMIN">
              <input
                type="checkbox"
                :disabled="!isSystemAdmin"
                v-model="adminRoleDelegation.allowEngineeringAdminUserCreation"
                class="h-5 w-5 rounded border-input bg-background text-amber-600 focus:ring-amber-500 shrink-0 cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
              />
            </RbacTooltip>
          </div>
        </CardContent>
      </Card>

      <!-- Master MFA & Inactivity Settings Card -->
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex items-center justify-between">
            <div>
              <CardTitle class="text-base text-foreground flex items-center gap-2">
                <KeyIcon class="h-5 w-5 text-indigo-600 dark:text-indigo-400" />
                Adaptive MFA Governance & Session Lifetimes
              </CardTitle>
              <CardDescription class="text-xs text-muted-foreground">
                Force multi-factor authentication (FIDO2 / WebAuthn / TOTP) for any group or role with configurable timeout thresholds.
              </CardDescription>
            </div>
            <div class="flex items-center gap-3">
              <span class="text-xs text-foreground font-medium">Global MFA Enforced</span>
              <input
                type="checkbox"
                v-model="mfaPolicy.enabled"
                class="h-5 w-5 rounded border-input bg-background text-indigo-600 focus:ring-indigo-500"
              />
            </div>
          </div>
        </CardHeader>
        <CardContent class="space-y-4">
          <div class="grid grid-cols-1 md:grid-cols-3 gap-4">
            <div>
              <label class="text-xs font-semibold text-muted-foreground">Default Timeout Threshold</label>
              <NativeSelect
                v-model="mfaPolicy.defaultThreshold"
                aria-label="Default Timeout Threshold"
                size="md"
                block
                wrapper-class="mt-1.5"
              >
                <option value="always">Always (Every sign-in)</option>
                <option value="12h">12 Hours</option>
                <option value="24h">24 Hours (Daily)</option>
                <option value="7d">Once a Week (7 Days)</option>
                <option value="14d">Bi-weekly (14 Days)</option>
                <option value="30d">Once a Month (30 Days)</option>
                <option value="90d">Quarterly (90 Days)</option>
                <option value="never">Never (Session TTL only)</option>
              </NativeSelect>
            </div>
            <div>
              <label class="text-xs font-semibold text-muted-foreground">Session Inactivity TTL (Minutes)</label>
              <Input type="number" v-model.number="authPolicy.sessionTtlMinutes" class="mt-1.5 bg-background border-border text-foreground" />
            </div>
            <div>
              <label class="text-xs font-semibold text-muted-foreground">Max Failed Login Lockout</label>
              <Input type="number" v-model.number="authPolicy.maxFailedLoginAttempts" class="mt-1.5 bg-background border-border text-foreground" />
            </div>
          </div>
        </CardContent>
      </Card>

      <!-- MFA Group & Role Threshold Enforcement Table -->
      <Card class="bg-card border-border">
        <CardHeader>
          <CardTitle class="text-base text-foreground flex items-center justify-between">
            <span>Enforced Group & Role Policies</span>
            <Badge variant="outline" class="border-indigo-500/40 text-indigo-600 dark:text-indigo-400">
              {{ mfaPolicy.rules.length }} Active Rules
            </Badge>
          </CardTitle>
          <CardDescription class="text-xs text-muted-foreground">
            Rules evaluate in sequence. Roles and security groups can have independent timeouts (e.g. Always for Sys Admins, Weekly for Engineers, Monthly for Technicians).
          </CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          <div class="overflow-x-auto rounded-lg border border-border">
            <table class="w-full text-left text-sm">
              <thead class="bg-muted/50 text-xs text-muted-foreground border-b border-border">
                <tr>
                  <th class="px-4 py-3">Target Scope</th>
                  <th class="px-4 py-3">Role / Security Group</th>
                  <th class="px-4 py-3">MFA Timeout Threshold</th>
                  <th class="px-4 py-3">Policy Rationale</th>
                  <th class="px-4 py-3 text-center">Enforce MFA</th>
                  <th class="px-4 py-3 text-right">Actions</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border font-sans">
                <tr v-for="rule in mfaPolicy.rules" :key="rule.id" class="hover:bg-muted/40 transition-colors">
                  <td class="px-4 py-3">
                    <Badge
                      :class="rule.targetType === 'role' ? 'bg-muted text-muted-foreground border-border' : 'bg-cyan-500/15 text-cyan-700 dark:text-cyan-300 border-cyan-500/30'"
                    >
                      {{ rule.targetType.toUpperCase() }}
                    </Badge>
                  </td>
                  <td class="px-4 py-3 font-semibold text-foreground">
                    {{ rule.targetName }}
                  </td>
                  <td class="px-4 py-3">
                    <div class="flex items-center gap-1.5">
                      <ClockIcon class="h-3.5 w-3.5 text-indigo-600 dark:text-indigo-400" />
                      <span class="font-mono text-xs text-indigo-700 dark:text-indigo-300">
                        <template v-if="rule.timeoutThreshold === 'always'">Always (Every sign-in)</template>
                        <template v-else-if="rule.timeoutThreshold === '7d'">Once a week (7 days)</template>
                        <template v-else-if="rule.timeoutThreshold === '30d'">Once a month (30 days)</template>
                        <template v-else-if="rule.timeoutThreshold === 'custom'">{{ rule.customDays }} days (Custom)</template>
                        <template v-else>{{ rule.timeoutThreshold }}</template>
                      </span>
                    </div>
                  </td>
                  <td class="px-4 py-3 text-xs text-muted-foreground">
                    {{ rule.description || 'Configured via governance policy' }}
                  </td>
                  <td class="px-4 py-3 text-center">
                    <input
                      type="checkbox"
                      v-model="rule.forceMfa"
                      class="h-4 w-4 rounded border-input bg-background text-indigo-600 focus:ring-indigo-500"
                    />
                  </td>
                  <td class="px-4 py-3 text-right">
                    <Button
                      variant="ghost"
                      size="sm"
                      class="text-rose-600 dark:text-rose-400 hover:text-rose-700 dark:hover:text-rose-300 hover:bg-rose-500/10 h-8 px-2"
                      @click="removeMfaRule(rule.id)"
                    >
                      <Trash2Icon class="h-4 w-4" />
                    </Button>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>

          <!-- Add Group / Role Rule Section -->
          <div class="p-4 rounded-lg border border-border bg-muted/30 space-y-3">
            <h4 class="text-xs font-semibold text-foreground uppercase tracking-wide flex items-center gap-1.5">
              <PlusIcon class="h-4 w-4 text-indigo-600 dark:text-indigo-400" />
              Add Group or Role MFA Requirement
            </h4>

            <div class="grid grid-cols-1 md:grid-cols-5 gap-3">
              <div>
                <label class="text-2xs font-medium text-muted-foreground">Target Type</label>
                <SegmentedControl
                  v-model="newRuleTargetType"
                  aria-label="Target Type"
                  :options="[{ value: 'group', label: 'Security Group' }, { value: 'role', label: 'System Role' }]"
                  block
                  class="mt-1"
                />
              </div>

              <div class="md:col-span-2">
                <label class="text-2xs font-medium text-muted-foreground">Group / Role Identifier (Query or Free Text)</label>
                <Input
                  v-model="newRuleTargetName"
                  placeholder="e.g. Quality Assurance or Maintenance Leads"
                  class="mt-1 h-8 bg-background border-border text-xs text-foreground"
                />
                <!-- Suggestions -->
                <div class="mt-1 flex flex-wrap gap-1">
                  <button
                    v-for="s in knownTargetSuggestions"
                    :key="s"
                    type="button"
                    @click="newRuleTargetName = s"
                    class="text-2xs px-1.5 py-0.5 rounded bg-muted hover:bg-muted/80 border border-border/50 text-foreground transition-colors"
                  >
                    {{ s }}
                  </button>
                </div>
              </div>

              <div>
                <label class="text-2xs font-medium text-muted-foreground">MFA Threshold</label>
                <NativeSelect
                  v-model="newRuleThreshold"
                  aria-label="MFA Threshold"
                  size="sm"
                  block
                  wrapper-class="mt-1"
                >
                  <option value="always">Always (Every sign-in)</option>
                  <option value="12h">12 Hours</option>
                  <option value="24h">24 Hours</option>
                  <option value="7d">Once a Week (7 days)</option>
                  <option value="14d">Bi-weekly (14 days)</option>
                  <option value="30d">Once a Month (30 days)</option>
                  <option value="90d">Quarterly (90 days)</option>
                  <option value="custom">Custom Days</option>
                </NativeSelect>
                <div v-if="newRuleThreshold === 'custom'" class="mt-1">
                  <Input
                    type="number"
                    min="1"
                    v-model.number="newRuleCustomDays"
                    placeholder="Days"
                    class="h-7 bg-background border-border text-xs text-foreground"
                  />
                </div>
              </div>

              <div class="flex items-end">
                <Button
                  size="sm"
                  class="w-full h-8 bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-medium"
                  :disabled="!newRuleTargetName.trim()"
                  @click="addMfaRule"
                >
                  <PlusIcon class="h-3.5 w-3.5 mr-1" />
                  Enforce Policy Rule
                </Button>
              </div>
            </div>
          </div>
        </CardContent>
      </Card>

      <!-- Interactive Live Evaluation Sandbox -->
      <MfaPolicySandbox />
    </div>

    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <!-- TAB 2: Active Directory & VLAN Host Discovery                     -->
    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <div v-if="activeTab === 'vlan-ad-import'" class="space-y-6">
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex flex-col md:flex-row md:items-center justify-between gap-4">
            <div>
              <CardTitle class="text-base text-foreground flex items-center gap-2">
                <FolderTreeIcon class="h-5 w-5 text-cyan-600 dark:text-cyan-400" />
                Active Directory Organizational Units (VLAN Partitioned)
              </CardTitle>
              <CardDescription class="text-xs text-muted-foreground">
                Discover factory floor IPCs, PLCs, and edge nodes grouped by network VLAN via corporate Active Directory OUs.
              </CardDescription>
            </div>
            <RbacButton
              size="sm"
              capability="canManageActiveDirectory"
              class="bg-cyan-600 hover:bg-cyan-500 text-white font-medium"
              @click="adHostModalOpen = true"
            >
              Launch Host Ingestion Wizard
            </RbacButton>
          </div>
        </CardHeader>
        <CardContent class="space-y-6">
          <!-- Summary Badges -->
          <div class="grid grid-cols-2 md:grid-cols-4 gap-4">
            <div class="p-3 rounded-lg bg-muted/40 border border-border">
              <div class="text-xs text-muted-foreground">Total OUs Discovered</div>
              <div class="text-xl font-bold text-foreground mt-1">{{ adOus.length }}</div>
            </div>
            <div class="p-3 rounded-lg bg-muted/40 border border-border">
              <div class="text-xs text-muted-foreground">Isolated VLANs</div>
              <div class="text-xl font-bold text-cyan-600 dark:text-cyan-400 mt-1">5 VLANs</div>
            </div>
            <div class="p-3 rounded-lg bg-muted/40 border border-border">
              <div class="text-xs text-muted-foreground">Candidate Edge Hosts</div>
              <div class="text-xl font-bold text-foreground mt-1">
                {{ adOus.reduce((acc, o) => acc + (o.candidateHosts?.length || 0), 0) }}
              </div>
            </div>
            <div class="p-3 rounded-lg bg-muted/40 border border-border">
              <div class="text-xs text-muted-foreground">Auto-Enroll Profiles</div>
              <div class="text-xl font-bold text-emerald-600 dark:text-emerald-400 mt-1">{{ ouRules.length }} Active</div>
            </div>
          </div>

          <!-- OUs Table -->
          <div class="overflow-x-auto rounded-lg border border-border">
            <table class="w-full text-left text-sm">
              <thead class="bg-muted/50 text-muted-foreground text-xs border-b border-border">
                <tr>
                  <th class="px-4 py-3">OU Name & Path</th>
                  <th class="px-4 py-3">VLAN ID & Subnet</th>
                  <th class="px-4 py-3">Factory Location</th>
                  <th class="px-4 py-3">Functional Purpose</th>
                  <th class="px-4 py-3">Technology Type</th>
                  <th class="px-4 py-3 text-right">Host Count</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border font-sans">
                <tr v-for="ou in adOus" :key="ou.ouPath" class="hover:bg-muted/40 transition-colors">
                  <td class="px-4 py-3">
                    <div class="font-semibold text-foreground">{{ ou.name }}</div>
                    <div class="text-2xs font-mono text-muted-foreground">{{ ou.ouPath }}</div>
                  </td>
                  <td class="px-4 py-3">
                    <Badge class="bg-cyan-500/15 text-cyan-700 dark:text-cyan-300 border-cyan-500/30 text-xs">
                      VLAN {{ ou.vlanId }}
                    </Badge>
                    <div class="text-2xs font-mono text-muted-foreground mt-0.5">{{ ou.subnet }}</div>
                  </td>
                  <td class="px-4 py-3 text-xs text-foreground">{{ ou.location }}</td>
                  <td class="px-4 py-3 text-xs text-muted-foreground">{{ ou.purpose }}</td>
                  <td class="px-4 py-3">
                    <Badge variant="outline" class="border-border text-foreground text-xs">
                      {{ ou.machineType }}
                    </Badge>
                  </td>
                  <td class="px-4 py-3 text-right font-mono font-semibold text-foreground">
                    {{ ou.candidateHosts?.length || 0 }}
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </CardContent>
      </Card>
    </div>

    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <!-- TAB 3: Project Root CA & OU Certificate Rules                     -->
    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <CertificatesSettingsTab v-if="activeTab === 'certificates'" v-model:message="message" v-model:error="error" v-model:ou-rules="ouRules" />

    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <!-- TAB 4: Agent Fleet Master Template                                -->
    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <div v-if="activeTab === 'agent-master'" class="space-y-6">
      <!-- Who the backend's rate limits are turning away (a flooding agent shows here). -->
      <ThrottledReportersPanel />
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex items-center justify-between">
            <div>
              <CardTitle class="text-base text-foreground">Edge Fleet Master Policy Template (V1)</CardTitle>
              <CardDescription class="text-xs text-muted-foreground">
                Enforces cryptographically signed baseline configurations, disk spool encryption, and execution constraints across all IPCs.
              </CardDescription>
            </div>
            <div class="flex items-center gap-3">
              <label v-if="isSystemAdmin" class="flex items-center gap-1.5 text-xs text-muted-foreground" data-testid="policy-push-all-orgs">
                <input v-model="policyPushAllOrganizations" type="checkbox" class="h-4 w-4 rounded border-input" />
                All organisations
              </label>
              <RbacButton size="sm" capability="canAdministerSystem" class="bg-primary hover:bg-primary/90 text-white text-xs" @click="saveCurrentCategory">
                <SendIcon class="h-3.5 w-3.5 mr-1.5" />
                {{ policyPushAllOrganizations && isSystemAdmin ? 'Push Policy to All Organisations' : 'Push Policy to Organisation' }}
              </RbacButton>
            </div>
          </div>
        </CardHeader>
        <CardContent class="space-y-6">
          <div class="grid grid-cols-1 md:grid-cols-2 gap-6">
            <div class="flex items-center justify-between p-4 rounded-lg border border-border bg-muted/40">
              <div>
                <div class="font-medium text-sm text-foreground">Hardware-Bound Cryptographic Sealing</div>
                <div class="text-xs text-muted-foreground mt-0.5">Binds secrets and agent tokens to CPU/Machine-ID and TPM state</div>
              </div>
              <input type="checkbox" v-model="masterPolicy.enforceHardwareBinding" class="h-5 w-5 rounded border-input bg-background text-muted-foreground focus:ring-ring" />
            </div>

            <div class="flex items-center justify-between p-4 rounded-lg border border-border bg-muted/40">
              <div>
                <div class="font-medium text-sm text-foreground">Allow Remote Diagnostic & File Checks</div>
                <div class="text-xs text-muted-foreground mt-0.5">Master kill-switch for remote commands (locked to Engineering role)</div>
              </div>
              <input type="checkbox" v-model="masterPolicy.allowRemoteExecution" class="h-5 w-5 rounded border-input bg-background text-muted-foreground focus:ring-ring" />
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">Offline Spool Encryption Mode</label>
              <NativeSelect
                v-model="masterPolicy.spoolEncryptionMode"
                aria-label="Offline Spool Encryption Mode"
                size="md"
                block
                wrapper-class="mt-1.5"
              >
                <option value="AES_256_GCM">AES-256-GCM Authenticated Envelope (Recommended)</option>
                <option value="DPAPI">Windows DPAPI Machine Scope</option>
                <option value="Plaintext">Plaintext (Development Only)</option>
              </NativeSelect>
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">PII & IP Scrubber Level</label>
              <SegmentedControl
                v-model="masterPolicy.piiScrubberStrictLevel"
                aria-label="PII & IP Scrubber Level"
                :options="[{ value: 'Strict', label: 'Strict' }, { value: 'Standard', label: 'Standard' }, { value: 'Disabled', label: 'Disabled' }]"
                block
                class="mt-1.5"
              />
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">Heartbeat Cadence (Seconds)</label>
              <Input v-model.number="masterPolicy.heartbeatIntervalSeconds" type="number" min="1" max="300" class="mt-1.5 font-mono text-sm bg-background border-border text-foreground" />
              <p class="text-2xs text-muted-foreground mt-1">Health check interval across edge client PC fleet (default: 10s)</p>
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">Process Memory Limit (MB)</label>
              <Input v-model.number="masterPolicy.maxMemoryMb" type="number" min="64" max="8192" class="mt-1.5 font-mono text-sm bg-background border-border text-foreground" />
              <p class="text-2xs text-muted-foreground mt-1">Triggers aggressive GC and supervisor watchdog alerts above threshold (default: 512MB)</p>
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">Offline Spool Disk Limit (MB)</label>
              <Input v-model.number="masterPolicy.maxSpoolDiskMb" type="number" min="50" max="50000" class="mt-1.5 font-mono text-sm bg-background border-border text-foreground" />
              <p class="text-2xs text-muted-foreground mt-1">Maximum local offline storage for buffered telemetry (default: 500MB)</p>
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">Egress Bandwidth Cap (Bytes/Sec)</label>
              <Input v-model.number="masterPolicy.maxNetworkEgressBytesPerSec" type="number" min="65536" class="mt-1.5 font-mono text-sm bg-background border-border text-foreground" />
              <p class="text-2xs text-muted-foreground mt-1">Token bucket rate limit per IPC client (1048576 = 1 MB/s)</p>
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">Deadband Delta Tolerance (%)</label>
              <Input v-model.number="masterPolicy.deadbandTolerancePercentage" type="number" step="0.1" min="0" max="50" class="mt-1.5 font-mono text-sm bg-background border-border text-foreground" />
              <p class="text-2xs text-muted-foreground mt-1">Suppresses telemetry transmission if drift is below threshold</p>
            </div>
          </div>
        </CardContent>
      </Card>
    </div>

    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <!-- TAB 5: OT Integrations                                            -->
    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <div v-if="activeTab === 'integrations'" class="space-y-6">
      <Card class="bg-card border-border">
        <CardHeader>
          <CardTitle class="text-base text-foreground">OPC UA & Copia Industrial Integrations</CardTitle>
          <CardDescription class="text-xs text-muted-foreground">Configure northbound SCADA bridges and PLC version control webhooks.</CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          <div class="grid grid-cols-1 md:grid-cols-2 gap-6">
            <div>
              <label class="text-xs font-semibold text-muted-foreground">OPC UA Server Endpoint</label>
              <Input v-model="integrations.opcUaEndpoint" class="mt-1.5 font-mono text-sm bg-background border-border text-foreground" />
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground">OPC UA Security Policy</label>
              <NativeSelect
                v-model="integrations.opcUaSecurityPolicy"
                aria-label="OPC UA Security Policy"
                size="md"
                block
                wrapper-class="mt-1.5"
              >
                <option value="Basic256Sha256">Basic256Sha256 (Sign & Encrypt)</option>
                <option value="Aes128_Sha256_RsaOaep">Aes128_Sha256_RsaOaep</option>
                <option value="None">None (Unsecured Ingestion)</option>
              </NativeSelect>
            </div>

            <div class="md:col-span-2">
              <label class="text-xs font-semibold text-muted-foreground">Copia Automation Webhook URL</label>
              <Input v-model="integrations.copiaWebhookUrl" class="mt-1.5 font-mono text-sm bg-background border-border text-foreground" />
            </div>
          </div>
        </CardContent>
      </Card>
    </div>

    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <!-- TAB 6: Modular Feature Governance & Decoupling                     -->
    <!-- ═══════════════════════════════════════════════════════════════════ -->
    <div v-if="activeTab === 'modules'" class="space-y-6" data-testid="tab-modules-content">
      <ModularFeaturesManager />
    </div>

    </template>

    <!-- Modals -->
    <AdHostImportModal
      :open="adHostModalOpen"
      :ous="adOus"
      @close="adHostModalOpen = false"
      @imported="() => loadAllData()"
    />
  </div>
</template>
