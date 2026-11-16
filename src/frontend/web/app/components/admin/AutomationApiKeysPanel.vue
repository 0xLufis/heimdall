<script setup lang="ts">
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, onMounted } from 'vue'
import { Button } from '@/components/ui/button'
import RbacButton from '@/components/common/RbacButton.vue'
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Badge } from '@/components/ui/badge'
import { RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import {
  PlusIcon,
  Trash2Icon,
  RefreshCwIcon,
  PlayIcon,
  CheckCircle2Icon,
  KeyIcon,
  CopyIcon,
  CheckIcon,
  TerminalIcon,
} from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { HEIMDALL_ROLES } from '~/utils/roles'
import { listItemContext } from '~/utils/contextMenuActions'
import { asFetchError } from '~/utils/fetchError'
import type { SafeAutomationApiKey } from '~/types/securityGroups'
import SkeletonTableRows from '~/components/skeletons/SkeletonTableRows.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'

/**
 * Outside-IT automation API keys (ServiceNow, Jira, Ansible, ...) on the security groups page:
 * issue / revoke keys, integration snippets and a sandbox that calls the automation API with a key
 * generated in this session. Page notices go through `error` / `successMsg`.
 */
defineProps<{
  /** IT / system administrators may issue keys. */
  canManage: boolean
}>()
const emit = defineEmits<{
  /** The sandbox created or updated a mapping. */
  mappingsChanged: []
}>()
const error = defineModel<string>('error', { required: true })
const successMsg = defineModel<string>('successMsg', { required: true })

const rolesList = [...HEIMDALL_ROLES]

// External IT Automation API Keys State
const apiKeys = ref<SafeAutomationApiKey[]>([])
const loadingKeys = ref(false)
const isCreatingKey = ref(false)
const newKeyName = ref('')
const newKeySystem = ref<'ServiceNow' | 'Jira' | 'Ansible' | 'PowerAutomate' | 'Custom'>('ServiceNow')
const newKeyScopes = ref<string[]>([
  'security_groups:read',
  'security_groups:write',
  'security_groups:evaluate',
  'tickets:create'
])
const newKeyExpiresDays = ref<number | null>(90)
const newKeyDescription = ref('')
const generatedRawKey = ref<string | null>(null)
const keyCopied = ref(false)

// Automation Interactive Sandbox State
const testAction = ref<'create_mapping' | 'evaluate'>('create_mapping')
const testTicketId = ref('INC0091823')
const testRequester = ref('controls.lead@factory.corp')
const testReason = ref('Emergency Controls Engineer Access for Line 06 Battery Line')
const testGroupId = ref('9a2f1c8e-3d4b-4f5a-8b1c-7e6d5a4f3b2c')
const testDisplayName = ref('OT Plant Battery Line Engineers')
const testMappedRole = ref('controls_engineer')
const testOrg = ref('Line 06 – Battery Module Line')
const automationOutput = ref<any>(null)
const isCallingAutomation = ref(false)
const activeDocTab = ref<'curl' | 'jira' | 'serviceNow' | 'python' | 'powershell'>('curl')

/** Right-click menu of an automation API key row. */
function apiKeyContext(k: SafeAutomationApiKey) {
  return listItemContext('API key', { id: k.id, name: k.name, code: k.keyPrefix }, [
    { id: 'copy-prefix', label: 'Copy Key Prefix', icon: 'copy', run: () => copyToClipboard(k.keyPrefix) },
    { id: 'revoke', label: 'Revoke Key', icon: 'delete', danger: true, run: () => handleRevokeKey(k.id) }
  ])
}

// ───────────────────────────────────────────────────────────
// External IT Automation API Keys Management & Sandbox Handlers
// ───────────────────────────────────────────────────────────
async function fetchApiKeys() {
  loadingKeys.value = true
  try {
    const res = await $fetch<SafeAutomationApiKey[]>('/api/security-groups/api-keys')
    apiKeys.value = res || []
  } catch (e) {
    console.error('Failed to load API keys:', e)
  } finally {
    loadingKeys.value = false
  }
}

async function handleGenerateKey() {
  if (!newKeyName.value.trim()) {
    error.value = 'Please provide an API Key name.'
    return
  }
  loadingKeys.value = true
  error.value = ''
  try {
    const res = await $fetch<{ success: boolean; apiKey: SafeAutomationApiKey; rawKey: string }>('/api/security-groups/api-keys', {
      method: 'POST',
      body: {
        name: newKeyName.value.trim(),
        systemType: newKeySystem.value,
        scopes: newKeyScopes.value,
        expiresInDays: newKeyExpiresDays.value,
        description: newKeyDescription.value.trim()
      }
    })
    generatedRawKey.value = res.rawKey
    newKeyName.value = ''
    newKeyDescription.value = ''
    await fetchApiKeys()
    successMsg.value = `API Key '${res.apiKey.name}' generated. Save your secret key now.`
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err.data?.message || 'Failed to generate API Key.'
  } finally {
    loadingKeys.value = false
  }
}

async function handleRevokeKey(id: string) {
  try {
    await $fetch(`/api/security-groups/api-keys/${id}`, {
      method: 'DELETE'
    })
    await fetchApiKeys()
    successMsg.value = 'API Key revoked successfully.'
    toast.success('API Key revoked successfully')
  } catch {
    error.value = 'Failed to revoke API Key.'
    toast.error('Failed to revoke API Key')
  }
}

function copyToClipboard(text: string) {
  if (typeof navigator !== 'undefined' && navigator.clipboard) {
    navigator.clipboard.writeText(text)
    keyCopied.value = true
    setTimeout(() => {
      keyCopied.value = false
    }, 2500)
  }
}

async function executeAutomationTest() {
  isCallingAutomation.value = true
  automationOutput.value = null
  // Only a key generated in this session: the raw secret is never stored or listed again.
  const authKey = generatedRawKey.value
  if (!authKey) {
    automationOutput.value = { status: 401, statusText: 'No key', data: 'Generate an API key first; its secret is shown only once.' }
    isCallingAutomation.value = false
    return
  }

  try {
    if (testAction.value === 'create_mapping') {
      const res = await $fetch<any>('/api/v1/automation/security-groups/mappings', {
        method: 'POST',
        headers: {
          'X-API-Key': authKey
        },
        body: {
          identityProvider: 'EntraID',
          groupIdentifier: testGroupId.value,
          displayName: testDisplayName.value,
          mappedRole: testMappedRole.value,
          organizationId: testOrg.value || null,
          ticketId: testTicketId.value,
          requestedBy: testRequester.value,
          reason: testReason.value
        }
      })
      automationOutput.value = {
        status: res?.created ? 201 : 200,
        statusText: res?.created ? 'Created' : 'Updated',
        data: res
      }
      successMsg.value = `Automation API call successful: mapping ${res?.created ? 'created' : 'updated'} (audited with ticket ${testTicketId.value || 'n/a'}).`
      emit('mappingsChanged')
    } else {
      const res = await $fetch<any>('/api/v1/automation/security-groups/evaluate', {
        method: 'POST',
        headers: {
          'X-API-Key': authKey
        },
        body: {
          groupIdentifiers: [testGroupId.value],
          ticketId: testTicketId.value,
          userEmail: testRequester.value
        }
      })
      automationOutput.value = {
        status: 200,
        statusText: 'OK',
        data: res
      }
    }
  } catch (caught) {
    const err = asFetchError(caught)
    automationOutput.value = {
      status: err.statusCode || 500,
      statusText: err.statusMessage || 'Error',
      data: err.data || err.message
    }
  } finally {
    isCallingAutomation.value = false
  }
}

// Skeleton rows in the server render and until the first key load settles; Refresh keeps the rows.
const { showSkeleton: keysFirstLoad, track: trackKeysLoad } = useInitialLoad(() => apiKeys.value.length > 0)

onMounted(() => {
  trackKeysLoad(fetchApiKeys())
})
</script>

<template>
    <!-- Outside IT Automation & External Ticketing System API -->
    <Card class="border-border/80 shadow-xs">
      <CardHeader>
        <div class="flex flex-col md:flex-row md:items-center justify-between gap-3">
          <div>
            <CardTitle class="text-base flex items-center gap-2">
              <KeyIcon class="h-5 w-5 text-amber-500" />
              <span>Outside IT Automation & External Ticketing API</span>
            </CardTitle>
            <CardDescription class="mt-1">
              Issue secure API Keys for external IT automation platforms (ServiceNow, Jira Service Management, Ansible, PowerShell) to dynamically provision security group mappings, pre-flight evaluate user claims, and auto-link change tickets.
            </CardDescription>
          </div>
          <div class="flex items-center gap-2 shrink-0">
            <Badge variant="outline" class="text-[11px] font-mono border-amber-500/40 text-amber-500 bg-amber-500/10">
              X-API-Key & Bearer Auth
            </Badge>
            <Button variant="outline" size="sm" @click="fetchApiKeys" :disabled="loadingKeys">
              <RefreshCwIcon class="h-3.5 w-3.5 mr-1.5" :class="{ 'animate-spin': loadingKeys }" />
              Refresh
            </Button>
            <RbacButton
              size="sm"
              :has-permission="canManage"
              :tooltip="RBAC_TOOLTIPS.IT_ADMIN"
              class="bg-amber-600 hover:bg-amber-700 text-white"
              @click="isCreatingKey = !isCreatingKey"
            >
              <PlusIcon class="h-4 w-4 mr-1.5" />
              Generate API Key
            </RbacButton>
          </div>
        </div>
      </CardHeader>
      <CardContent class="space-y-5">
        <!-- One-Time Secret Key Reveal Alert -->
        <div 
          v-if="generatedRawKey" 
          class="p-4 rounded-lg bg-emerald-500/15 border border-emerald-500/30 text-emerald-900 dark:text-emerald-200 space-y-2"
        >
          <div class="flex items-center justify-between">
            <div class="flex items-center gap-2 font-semibold text-sm">
              <CheckCircle2Icon class="h-4 w-4 text-emerald-500 shrink-0" />
              <span>New API Key Generated Successfully</span>
            </div>
            <Button variant="ghost" size="sm" class="h-6 text-xs" @click="generatedRawKey = null">
              Dismiss
            </Button>
          </div>
          <p class="text-xs text-muted-foreground">
            Please copy this secret key now. Heimdall stores only a cryptographic SHA-256 hash; this plain secret cannot be retrieved again.
          </p>
          <div class="flex items-center gap-2 pt-1">
            <input 
              readonly 
              :value="generatedRawKey" 
              class="flex-1 font-mono text-xs bg-background/80 border border-border px-3 py-1.5 rounded text-foreground select-all focus:outline-none focus:ring-1 focus:ring-emerald-500" 
            />
            <Button size="sm" variant="outline" class="h-8 shrink-0 text-xs" @click="copyToClipboard(generatedRawKey)">
              <CheckIcon v-if="keyCopied" class="h-3.5 w-3.5 mr-1.5 text-emerald-500" />
              <CopyIcon v-else class="h-3.5 w-3.5 mr-1.5" />
              {{ keyCopied ? 'Copied!' : 'Copy Key' }}
            </Button>
          </div>
        </div>

        <!-- Key Generation Form Card -->
        <div v-if="isCreatingKey" class="p-4 rounded-lg bg-muted/40 border border-border space-y-4">
          <div class="flex items-center justify-between">
            <h4 class="text-sm font-semibold text-foreground flex items-center gap-2">
              <KeyIcon class="h-4 w-4 text-amber-500" />
              Generate Automation API Key for Outside IT
            </h4>
            <Button variant="ghost" size="sm" class="h-7 text-xs" @click="isCreatingKey = false">
              Cancel
            </Button>
          </div>

          <div class="grid grid-cols-1 md:grid-cols-3 gap-4">
            <div class="md:col-span-2">
              <label class="text-xs font-semibold text-muted-foreground uppercase">Key Name / Integration Label</label>
              <Input 
                v-model="newKeyName" 
                placeholder="e.g. ServiceNow ITSM - Emergency Delegation Workflow" 
                class="mt-1" 
              />
            </div>
            <div>
              <label class="text-xs font-semibold text-muted-foreground uppercase">Target IT System</label>
              <NativeSelect
                v-model="newKeySystem"
                aria-label="Target IT System"
                size="md"
                block
                wrapper-class="mt-1"
              >
                <option value="ServiceNow">ServiceNow (ITSM / REST Message)</option>
                <option value="Jira">Jira Service Management (Webhooks)</option>
                <option value="Ansible">Ansible / DevOps Pipeline</option>
                <option value="PowerAutomate">Microsoft Power Automate</option>
                <option value="Custom">Custom IT Script / Python / PowerShell</option>
              </NativeSelect>
            </div>
          </div>

          <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
            <div>
              <label class="text-xs font-semibold text-muted-foreground uppercase">Granted Scopes / Capabilities</label>
              <div class="mt-1.5 space-y-1.5 p-3 rounded border border-input bg-background text-xs">
                <label class="flex items-center gap-2 cursor-pointer">
                  <input type="checkbox" value="security_groups:read" v-model="newKeyScopes" class="rounded border-input text-amber-600 focus:ring-amber-500" />
                  <span><code>security_groups:read</code> - Query active group mappings & OUs</span>
                </label>
                <label class="flex items-center gap-2 cursor-pointer">
                  <input type="checkbox" value="security_groups:write" v-model="newKeyScopes" class="rounded border-input text-amber-600 focus:ring-amber-500" />
                  <span><code>security_groups:write</code> - Create, update, deprovision group mappings</span>
                </label>
                <label class="flex items-center gap-2 cursor-pointer">
                  <input type="checkbox" value="security_groups:evaluate" v-model="newKeyScopes" class="rounded border-input text-amber-600 focus:ring-amber-500" />
                  <span><code>security_groups:evaluate</code> - Pre-flight claims check for ticket approvals</span>
                </label>
                <label class="flex items-center gap-2 cursor-pointer">
                  <input type="checkbox" value="tickets:create" v-model="newKeyScopes" class="rounded border-input text-amber-600 focus:ring-amber-500" />
                  <span><code>tickets:create</code> - Auto-link & record Heimdall audit governance tickets</span>
                </label>
              </div>
            </div>

            <div>
              <label class="text-xs font-semibold text-muted-foreground uppercase">Key Expiration Period</label>
              <SegmentedControl
                v-model="newKeyExpiresDays"
                aria-label="Key Expiration Period"
                :options="[{ value: 30, label: '30 days' }, { value: 90, label: '90 days' }, { value: 365, label: '1 year' }, { value: null, label: 'Never' }]"
                block
                class="mt-1.5"
              />

              <label class="text-xs font-semibold text-muted-foreground uppercase mt-3 block">Description / Change Note (Optional)</label>
              <Input 
                v-model="newKeyDescription" 
                placeholder="e.g. Used by ServiceNow Change Request automation runner" 
                class="mt-1" 
              />
            </div>
          </div>

          <div class="flex justify-end gap-2 pt-1">
            <Button variant="ghost" size="sm" @click="isCreatingKey = false">Cancel</Button>
            <Button size="sm" class="bg-amber-600 hover:bg-amber-700 text-white" @click="handleGenerateKey" :disabled="loadingKeys">
              <KeyIcon class="h-3.5 w-3.5 mr-1.5" />
              Generate Secret Key
            </Button>
          </div>
        </div>

        <!-- Registered API Keys Table -->
        <div class="overflow-x-auto rounded-md border border-border">
          <table class="w-full text-sm text-left">
            <thead class="bg-muted/50 text-muted-foreground text-xs uppercase border-b border-border">
              <tr>
                <th class="px-4 py-3">Key Label & Target System</th>
                <th class="px-4 py-3">Key Prefix (Masked)</th>
                <th class="px-4 py-3">Permissions / Scopes</th>
                <th class="px-4 py-3">Created & Expiration</th>
                <th class="px-4 py-3">Last Activity</th>
                <th class="px-4 py-3">Status</th>
                <th class="px-4 py-3 text-right">Actions</th>
              </tr>
            </thead>
            <tbody class="divide-y divide-border">
              <tr v-for="k in apiKeys" :key="k.id" v-ctx="apiKeyContext(k)" class="hover:bg-muted/30 transition-colors">
                <td class="px-4 py-3">
                  <div class="font-semibold text-foreground text-xs">{{ k.name }}</div>
                  <div class="text-[11px] text-muted-foreground flex items-center gap-1 mt-0.5">
                    <span class="inline-block w-1.5 h-1.5 rounded-full bg-amber-500"></span>
                    <span>{{ k.systemType }}</span>
                    <span v-if="k.description" class="truncate max-w-[200px]" :title="k.description">({{ k.description }})</span>
                  </div>
                </td>
                <td class="px-4 py-3">
                  <div class="inline-flex items-center gap-1.5 font-mono text-xs bg-muted/60 px-2 py-0.5 rounded border border-border/50 text-muted-foreground">
                    <span>{{ k.keyPrefix }}</span>
                    <button 
                      class="hover:text-foreground transition-colors cursor-pointer" 
                      title="Copy Key Prefix"
                      @click="copyToClipboard(k.keyPrefix)"
                    >
                      <CopyIcon class="size-3" />
                    </button>
                  </div>
                </td>
                <td class="px-4 py-3">
                  <div class="flex flex-wrap gap-1">
                    <Badge 
                      v-for="s in k.scopes" 
                      :key="s" 
                      variant="secondary" 
                      class="text-[10px] font-mono font-normal px-1.5 py-0"
                    >
                      {{ s.replace('security_groups:', 'sg:') }}
                    </Badge>
                  </div>
                </td>
                <td class="px-4 py-3 text-xs text-muted-foreground">
                  <div>{{ new Date(k.createdAt).toLocaleDateString() }}</div>
                  <div v-if="k.expiresAt" class="text-[10px] text-amber-500 font-mono">
                    Exp: {{ new Date(k.expiresAt).toLocaleDateString() }}
                  </div>
                  <div v-else class="text-[10px] text-emerald-500 font-mono">
                    Never Expires
                  </div>
                </td>
                <td class="px-4 py-3 text-xs text-muted-foreground font-mono">
                  {{ k.lastUsedAt ? new Date(k.lastUsedAt).toLocaleString() : 'Never used' }}
                </td>
                <td class="px-4 py-3">
                  <Badge 
                    :variant="k.isActive ? 'default' : 'secondary'"
                    class="text-[10px] uppercase font-bold"
                    :class="k.isActive ? 'bg-emerald-600 text-white' : 'bg-muted text-muted-foreground'"
                  >
                    {{ k.isActive ? 'Active' : 'Revoked' }}
                  </Badge>
                </td>
                <td class="px-4 py-3 text-right">
                  <RbacButton
                    :has-permission="canManage"
                    :tooltip="RBAC_TOOLTIPS.IT_ADMIN"
                    variant="ghost"
                    size="icon"
                    class="h-7 w-7 text-destructive hover:text-destructive"
                    title="Revoke API Key"
                    @click="handleRevokeKey(k.id)"
                  >
                    <Trash2Icon class="h-3.5 w-3.5" />
                  </RbacButton>
                </td>
              </tr>
              <SkeletonTableRows v-if="keysFirstLoad" :rows="3" :columns="7" />
              <tr v-else-if="apiKeys.length === 0">
                <td colspan="7" class="px-4 py-6 text-center text-muted-foreground text-xs">
                  <div v-if="loadingKeys" class="flex items-center justify-center gap-2">
                    <RefreshCwIcon class="h-3.5 w-3.5 animate-spin" />
                    <span>Loading API Keys...</span>
                  </div>
                  <span v-else>No outside IT automation API keys registered yet. Click "Generate API Key" to authorize ticketing systems.</span>
                </td>
              </tr>
            </tbody>
          </table>
        </div>

        <!-- Ticketing Integration Docs & Interactive Sandbox Tabs -->
        <div class="border border-border/80 rounded-lg p-4 bg-muted/20 space-y-4">
          <div class="flex flex-col md:flex-row md:items-center justify-between gap-3 border-b border-border/60 pb-3">
            <div>
              <h4 class="text-sm font-semibold text-foreground flex items-center gap-2">
                <TerminalIcon class="h-4 w-4 text-primary" />
                Integration Code Snippets & Interactive Ticketing Sandbox
              </h4>
              <p class="text-xs text-muted-foreground mt-0.5">
                Ready-to-use payloads and scripts for ServiceNow Flow Designer, Jira Webhooks, and direct REST clients.
              </p>
            </div>
            <!-- Doc Language Selector -->
            <div class="flex items-center gap-1 bg-muted/60 p-1 rounded-md border border-border/50 text-xs">
              <button 
                v-for="tab in (['curl', 'jira', 'serviceNow', 'python', 'powershell'] as const)" 
                :key="tab"
                class="px-2.5 py-1 rounded transition-colors capitalize text-xs"
                :class="activeDocTab === tab ? 'bg-background font-semibold text-foreground shadow-xs' : 'text-muted-foreground hover:text-foreground'"
                @click="activeDocTab = tab"
              >
                {{ tab === 'serviceNow' ? 'ServiceNow' : tab === 'jira' ? 'Jira' : tab === 'powershell' ? 'PowerShell' : tab }}
              </button>
            </div>
          </div>

          <!-- Tab Content: Code Snippet -->
          <div class="relative">
            <pre class="p-3.5 rounded-md bg-zinc-950 text-zinc-100 font-mono text-xs overflow-x-auto border border-zinc-800 leading-relaxed selection:bg-primary/30"><code><template v-if="activeDocTab === 'curl'">curl -X POST https://heimdall.plant.corp/api/v1/automation/security-groups/mappings \
  -H "X-API-Key: {{ generatedRawKey || 'hmd_auto_your_key_here' }}" \
  -H "Content-Type: application/json" \
  -d '{
    "identityProvider": "EntraID",
    "groupIdentifier": "9a2f1c8e-3d4b-4f5a-8b1c-7e6d5a4f3b2c",
    "displayName": "OT Plant Battery Line Engineers",
    "mappedRole": "controls_engineer",
    "organizationId": "Line 06 – Battery Module Line",
    "ticketId": "INC0091823",
    "requestedBy": "controls.lead@factory.corp",
    "reason": "Emergency Controls Engineer Access for Line 06 Battery Line",
    "autoCreateAuditTicket": true
  }'</template><template v-else-if="activeDocTab === 'serviceNow'">// In ServiceNow Scripted REST Message / Flow Designer Action
var request = new sn_ws.RESTMessageV2();
request.setEndpoint('https://heimdall.plant.corp/api/v1/automation/security-groups/mappings');
request.setHttpMethod('POST');
request.setRequestHeader('X-API-Key', '{{ generatedRawKey || "hmd_auto_your_key_here" }}');
request.setRequestHeader('Content-Type', 'application/json');

var payload = {
  identityProvider: 'EntraID',
  groupIdentifier: current.variables.ad_group_id.toString(),
  displayName: current.variables.group_name.toString(),
  mappedRole: current.variables.target_role.toString(),
  organizationId: 'Line 06 – Battery Module Line',
  ticketId: current.getValue('number'), // e.g. RITM004128
  requestedBy: current.requested_for.getDisplayValue(),
  reason: current.getValue('short_description'),
  autoCreateAuditTicket: true
};

request.setRequestBody(JSON.stringify(payload));
var response = request.execute();</template><template v-else-if="activeDocTab === 'jira'"><span v-pre>// Jira Automation Rule -> Action: "Send web request"
// URL: https://heimdall.plant.corp/api/v1/automation/security-groups/mappings
// Method: POST
// Headers:
//   X-API-Key: {{ generatedRawKey || "hmd_auto_jira_demo_1a2b3c4d5e6f7a8b9c" }}
//   Content-Type: application/json
// Body: Custom data:
{
  "identityProvider": "EntraID",
  "groupIdentifier": "{{issue.customfield_10020}}",
  "displayName": "{{issue.summary}}",
  "mappedRole": "controls_engineer",
  "organizationId": "Line 06 – Battery Module Line",
  "ticketId": "{{issue.key}}",
  "requestedBy": "{{issue.reporter.emailAddress}}",
  "reason": "{{issue.description}}",
  "autoCreateAuditTicket": true
}</span></template><template v-else-if="activeDocTab === 'python'">import requests

HEIMDALL_URL = "https://heimdall.plant.corp"
API_KEY = "{{ generatedRawKey || 'hmd_auto_your_key_here' }}"

response = requests.post(
    f"{HEIMDALL_URL}/api/v1/automation/security-groups/mappings",
    headers={
        "X-API-Key": API_KEY,
        "Content-Type": "application/json"
    },
    json={
        "identityProvider": "EntraID",
        "groupIdentifier": "9a2f1c8e-3d4b-4f5a-8b1c-7e6d5a4f3b2c",
        "displayName": "OT Plant Battery Line Engineers",
        "mappedRole": "controls_engineer",
        "organizationId": "Line 06 – Battery Module Line",
        "ticketId": "CHG0028192",
        "requestedBy": "lead.controls@plant.corp",
        "reason": "Scheduled change request approval",
        "autoCreateAuditTicket": True
    },
    timeout=10
)
print("Response:", response.status_code, response.json())</template><template v-else-if="activeDocTab === 'powershell'">$headers = @{
    "X-API-Key" = "{{ generatedRawKey || 'hmd_auto_your_key_here' }}"
    "Content-Type" = "application/json"
}

$body = @{
    identityProvider = "ActiveDirectory"
    groupIdentifier = "CN=OT-Controls-Engineers,OU=Groups,DC=factory,DC=corp"
    displayName = "On-Prem Controls Engineers"
    mappedRole = "engineer"
    organizationId = "Production Floor B"
    ticketId = "INC-10928"
    requestedBy = "it.support@factory.corp"
    reason = "Automated Active Directory sync from ticketing pipeline"
    autoCreateAuditTicket = $true
} | ConvertTo-Json

$response = Invoke-RestMethod -Uri "https://heimdall.plant.corp/api/v1/automation/security-groups/mappings" -Method Post -Headers $headers -Body $body
$response | ConvertTo-Json -Depth 4</template></code></pre>
          </div>

          <!-- Interactive Test Runner -->
          <div class="pt-2 border-t border-border/50">
            <h5 class="text-xs font-semibold text-muted-foreground uppercase mb-3 flex items-center gap-1.5">
              <PlayIcon class="size-3 text-amber-500" />
              Live Interactive Automation API Sandbox
            </h5>

            <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
              <div class="space-y-3">
                <div class="grid grid-cols-2 gap-2">
                  <div>
                    <label class="text-[11px] font-semibold text-muted-foreground uppercase">Target Action</label>
                    <SegmentedControl
                      v-model="testAction"
                      aria-label="Target Action"
                      :options="[{ value: 'create_mapping', label: 'Fulfill Ticket & Provision Mapping' }, { value: 'evaluate', label: 'Pre-flight Evaluate User Claims' }]"
                      block
                      class="mt-1"
                    />
                  </div>
                  <div>
                    <label class="text-[11px] font-semibold text-muted-foreground uppercase">External Ticket ID</label>
                    <Input v-model="testTicketId" placeholder="e.g. INC0091823" class="mt-1 h-8 text-xs font-mono" />
                  </div>
                </div>

                <div class="grid grid-cols-2 gap-2">
                  <div>
                    <label class="text-[11px] font-semibold text-muted-foreground uppercase">Group Identifier (GUID/DN)</label>
                    <Input v-model="testGroupId" class="mt-1 h-8 text-xs font-mono" />
                  </div>
                  <div>
                    <label class="text-[11px] font-semibold text-muted-foreground uppercase">Display Name</label>
                    <Input v-model="testDisplayName" class="mt-1 h-8 text-xs" />
                  </div>
                </div>

                <div class="grid grid-cols-2 gap-2">
                  <div>
                    <label class="text-[11px] font-semibold text-muted-foreground uppercase">Target Role</label>
                    <SearchableSelect
                      v-model="testMappedRole"
                      aria-label="Target Role"
                      :options="rolesList.map(r => ({ id: r, label: r }))"
                      size="sm"
                      class="mt-1"
                    />
                  </div>
                  <div>
                    <label class="text-[11px] font-semibold text-muted-foreground uppercase">Target Plant Floor / Org</label>
                    <Input v-model="testOrg" class="mt-1 h-8 text-xs" />
                  </div>
                </div>

                <div>
                  <label class="text-[11px] font-semibold text-muted-foreground uppercase">Requester Email & Justification</label>
                  <div class="grid grid-cols-2 gap-2 mt-1">
                    <Input v-model="testRequester" placeholder="engineer@plant.corp" class="h-8 text-xs" />
                    <Input v-model="testReason" placeholder="Reason for change..." class="h-8 text-xs" />
                  </div>
                </div>

                <Button 
                  size="sm" 
                  class="w-full bg-amber-600 hover:bg-amber-700 text-white text-xs h-8"
                  :disabled="isCallingAutomation"
                  @click="executeAutomationTest"
                >
                  <RefreshCwIcon v-if="isCallingAutomation" class="size-3.5 mr-1.5 animate-spin" />
                  <PlayIcon v-else class="size-3.5 mr-1.5" />
                  Execute Automation Webhook Request
                </Button>
              </div>

              <!-- Output Pane -->
              <div class="bg-background/80 rounded-md border border-border p-3 flex flex-col justify-between">
                <div>
                  <div class="flex items-center justify-between pb-2 border-b border-border/50 text-xs font-mono">
                    <span class="text-muted-foreground">HTTP Response:</span>
                    <Badge 
                      v-if="automationOutput" 
                      :variant="automationOutput.status < 300 ? 'default' : 'destructive'"
                      class="text-[10px] font-mono"
                      :class="automationOutput.status < 300 ? 'bg-emerald-600 text-white' : ''"
                    >
                      {{ automationOutput.status }} {{ automationOutput.statusText }}
                    </Badge>
                    <span v-else class="text-[11px] text-muted-foreground">Idle</span>
                  </div>

                  <div v-if="automationOutput" class="mt-2 text-xs font-mono overflow-auto max-h-[190px]">
                    <pre class="text-[11px] text-foreground leading-snug"><code>{{ JSON.stringify(automationOutput.data, null, 2) }}</code></pre>
                  </div>
                  <div v-else class="text-xs text-muted-foreground text-center py-10 italic">
                    Click "Execute Automation Webhook Request" to simulate how ServiceNow or Jira executes this API call with the API key.
                  </div>
                </div>

              </div>
            </div>
          </div>
        </div>
      </CardContent>
    </Card>
</template>
