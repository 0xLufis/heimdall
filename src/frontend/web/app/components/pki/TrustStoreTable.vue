<script setup lang="ts">
import { countLabel } from '~/utils/plural'
import { formatDate } from '~/utils/dateFormat'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { Download, Plus } from 'lucide-vue-next'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '~/components/ui/card'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import RbacButton from '~/components/common/RbacButton.vue'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import {
  canBindTrustOrganization, certificatePemProblem, countPemCertificates, expiryState, isHeimdallSource, isTrusted,
  PLATFORM_TRUST_LABEL, trustOrganizationLabel, trustSourceLabel, type TrustedCa
} from '~/utils/pki'
import { downloadText, safeFileName } from '~/utils/fileDownload'
import { fetchErrorMessage } from '~/utils/fetchError'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { useConfirmDialog } from '~/composables/useConfirmDialog'

/**
 * The trust store (`trusted_ca_certificates`): every CA Heimdall trusts for chain validation of user
 * and computer certificates. Trust is global, so changing it is for platform administrators
 * (SystemAdministration): import AD / enterprise CA chains, disable a CA to stop trusting it (the row
 * stays for the audit trail) or remove it (not the active Heimdall CA). Every change pushes the new
 * trust bundle to the agents automatically. An external (AD or imported) CA can be bound to one organisation, at
 * import or later (`PUT trust-store/{id}/organization`): its certificates then authenticate and map only inside
 * it; without one it is a platform CA for every organisation. Heimdall's own CAs are always platform CAs.
 */
const props = withDefaults(defineProps<{
  rows: TrustedCa[]
  /** Organisation names by id (`useOrganizationNames`), for the organisation column and choices. */
  organizations?: Record<string, string>
  importTrustedCa: (pem: string, source: string, notes: string, organizationId: string | null) => Promise<number>
  setTrust: (id: string, enabled: boolean) => Promise<void>
  setTrustOrganization?: (id: string, organizationId: string | null) => Promise<void>
  removeTrustedCa?: (id: string) => Promise<void>
}>(), { organizations: () => ({}), setTrustOrganization: undefined, removeTrustedCa: undefined })

/** Organisations to choose from, by name. */
const organizationChoices = computed(() => Object.entries(props.organizations).sort((a, b) => a[1].localeCompare(b[1])))

// Bind / rebind dialog: '' = platform CA.
const bindRow = ref<TrustedCa | null>(null)
const bindTarget = ref('')
const binding = ref(false)
const bindError = ref('')

function openBind(row: TrustedCa) {
  bindRow.value = row
  bindTarget.value = row.organizationId ?? ''
  bindError.value = ''
}

function closeBind(open: boolean) {
  if (!open && !binding.value) bindRow.value = null
}

async function submitBind() {
  const row = bindRow.value
  if (!row || !props.setTrustOrganization || binding.value) return
  const target = bindTarget.value || null
  binding.value = true
  bindError.value = ''
  try {
    await props.setTrustOrganization(row.id, target)
    toast.success(target ? `${row.subject} now vouches only for ${trustOrganizationLabel(target, props.organizations)}.` : `${row.subject} is a platform CA again.`)
    bindRow.value = null
  } catch (e) {
    bindError.value = fetchErrorMessage(e, 'The organisation could not be changed.')
  } finally {
    binding.value = false
  }
}

const confirmDialog = useConfirmDialog()

async function remove(row: TrustedCa) {
  if (!props.removeTrustedCa) return
  if (!(await confirmDialog.ask({ title: `Remove ${row.subject} from the trust store?`, description: 'Certificates chaining only to it stop validating.', confirmLabel: 'Remove CA' }))) return
  busyId.value = row.id
  try {
    await props.removeTrustedCa(row.id)
    toast.success(`Removed ${row.subject}; agents get the new trust bundle.`)
  } catch (e) {
    toast.error(fetchErrorMessage(e, 'The CA could not be removed.'))
  } finally {
    busyId.value = ''
  }
}

const showImport = ref(false)
const pem = ref('')
const source = ref<'imported' | 'ad'>('ad')
const notes = ref('')
const importOrganization = ref('')
const busyId = ref('')
const importing = ref(false)

const listed = computed(() => props.rows.filter(r => r.status !== 'PendingSignature'))
const pemError = computed(() => (pem.value ? certificatePemProblem(pem.value, 'The CA certificate PEM') : null))
const pemCount = computed(() => countPemCertificates(pem.value))

function statusClass(row: TrustedCa) {
  if (row.status === 'Active') return 'bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border-emerald-500/30'
  if (row.status === 'Superseded') return 'bg-sky-500/10 text-sky-700 dark:text-sky-400 border-sky-500/30'
  return 'bg-muted text-muted-foreground border-border'
}

function fmt(date: string | null) {
  return date ? formatDate(date) : '-'
}

async function handleImport() {
  if (!pem.value || pemError.value) return
  importing.value = true
  try {
    const count = await props.importTrustedCa(pem.value, source.value, notes.value, importOrganization.value || null)
    toast.success(`${countLabel(count, 'CA certificate')} trusted.`)
    pem.value = ''
    notes.value = ''
    importOrganization.value = ''
    showImport.value = false
  } catch (e) {
    toast.error(fetchErrorMessage(e, 'The CA certificates were refused.'))
  } finally {
    importing.value = false
  }
}

async function toggle(row: TrustedCa) {
  const enable = !isTrusted(row.status)
  busyId.value = row.id
  try {
    await props.setTrust(row.id, enable)
    toast.success(enable ? `Trusting ${row.subject} again.` : `No longer trusting ${row.subject}.`)
  } catch (e) {
    toast.error(fetchErrorMessage(e, 'The trust status could not be changed.'))
  } finally {
    busyId.value = ''
  }
}
</script>

<template>
  <Card class="bg-card border-border">
    <CardHeader class="flex flex-row items-start justify-between gap-4">
      <div>
        <CardTitle class="text-base">Trust store</CardTitle>
        <CardDescription class="text-xs">
          CA certificates Heimdall trusts (Active and Superseded). Agents get the same set as their trust bundle: every change
          here (add, disable, enable, remove) pushes the new bundle to them automatically.
        </CardDescription>
      </div>
      <RbacButton size="sm" capability="canAdministerSystem" class="text-xs shrink-0" data-testid="pki-trust-import-toggle" @click="showImport = !showImport">
        <Plus class="w-3.5 h-3.5 mr-1.5" /> Add trusted CA
      </RbacButton>
    </CardHeader>
    <CardContent class="space-y-4">
      <div v-if="showImport" class="space-y-3 rounded-lg border border-border p-4" data-testid="pki-trust-import">
        <label class="text-xs font-medium block">CA certificates, PEM (root and intermediates; certificates only)</label>
        <textarea v-model="pem" rows="6" placeholder="-----BEGIN CERTIFICATE-----" class="w-full rounded-md border border-border bg-background px-3 py-2 text-2xs font-mono" />
        <p v-if="pemError" class="text-xs text-destructive">{{ pemError }}</p>
        <p v-else-if="pemCount" class="text-xs text-muted-foreground">{{ countLabel(pemCount, 'certificate') }} found.</p>
        <p class="text-xs text-muted-foreground">
          A CA bound to an organisation vouches only for that organisation's client PCs and members; a platform CA for every organisation.
        </p>
        <div class="flex flex-col md:flex-row gap-2">
          <SegmentedControl
            v-model="source"
            aria-label="Source"
            :options="[{ value: 'ad', label: 'Active Directory CA' }, { value: 'imported', label: 'Other imported CA' }]"
            block
          />
          <NativeSelect v-model="importOrganization" size="sm" aria-label="Organisation" data-testid="pki-trust-import-organization">
            <NativeSelectOption value="">{{ PLATFORM_TRUST_LABEL }}</NativeSelectOption>
            <NativeSelectOption v-for="[id, name] in organizationChoices" :key="id" :value="id">{{ name }}</NativeSelectOption>
          </NativeSelect>
          <Input v-model="notes" placeholder="Notes (optional)" class="text-xs" maxlength="1000" />
          <RbacButton size="sm" capability="canAdministerSystem" class="text-xs shrink-0" :disabled="importing || !pem || !!pemError" data-testid="pki-trust-import-submit" @click="handleImport">
            Trust
          </RbacButton>
        </div>
      </div>

      <div class="overflow-x-auto">
        <table class="w-full text-xs">
          <thead class="text-left text-muted-foreground border-b border-border">
            <tr>
              <th class="py-2 pr-3">Subject</th>
              <th class="py-2 pr-3">Source</th>
              <th class="py-2 pr-3">Organisation</th>
              <th class="py-2 pr-3">Valid to</th>
              <th class="py-2 pr-3">Status</th>
              <th class="py-2 pr-3 text-right">Actions</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in listed" :key="row.id" class="border-b border-border/60" data-testid="pki-trust-row">
              <td class="py-2 pr-3">
                <div class="font-mono break-all">{{ row.subject }}</div>
                <div class="text-muted-foreground font-mono text-2xs break-all">{{ row.thumbprint }}</div>
                <div v-if="row.notes" class="text-muted-foreground text-2xs">{{ row.notes }}</div>
              </td>
              <td class="py-2 pr-3">{{ trustSourceLabel(row.source) }}</td>
              <td class="py-2 pr-3" data-testid="pki-trust-organization">{{ trustOrganizationLabel(row.organizationId, organizations) }}</td>
              <td class="py-2 pr-3" :class="expiryState(row.validTo) === 'expired' ? 'text-destructive' : expiryState(row.validTo) === 'expiring' ? 'text-amber-600 dark:text-amber-400' : ''">
                {{ fmt(row.validTo) }}
              </td>
              <td class="py-2 pr-3"><Badge variant="outline" :class="statusClass(row)">{{ row.status }}</Badge></td>
              <td class="py-2 pr-3 text-right whitespace-nowrap">
                <Button v-if="row.rawPem" size="sm" variant="ghost" class="text-xs h-7" title="Download PEM" @click="downloadText(row.rawPem!, `${safeFileName(row.subject, 'ca')}.crt`, 'application/x-x509-ca-cert')">
                  <Download class="w-3.5 h-3.5" />
                </Button>
                <RbacButton
                  v-if="setTrustOrganization && canBindTrustOrganization(row)"
                  size="sm" variant="ghost" capability="canAdministerSystem" mode="hide" class="text-xs h-7"
                  :disabled="busyId === row.id"
                  data-testid="pki-trust-bind"
                  @click="openBind(row)"
                >
                  Organisation
                </RbacButton>
                <RbacButton
                  v-if="!(isHeimdallSource(row.source) && row.status === 'Active')"
                  size="sm" variant="outline" capability="canAdministerSystem" class="text-xs h-7"
                  :disabled="busyId === row.id"
                  @click="toggle(row)"
                >
                  {{ isTrusted(row.status) ? 'Disable' : 'Enable' }}
                </RbacButton>
                <RbacButton
                  v-if="removeTrustedCa && !(isHeimdallSource(row.source) && row.status === 'Active')"
                  size="sm" variant="ghost" capability="canAdministerSystem" class="text-xs h-7 text-destructive"
                  :disabled="busyId === row.id"
                  data-testid="pki-trust-remove"
                  @click="remove(row)"
                >
                  Remove
                </RbacButton>
              </td>
            </tr>
            <tr v-if="listed.length === 0">
              <td colspan="6" class="py-6 text-center text-muted-foreground">No trusted CA certificates yet.</td>
            </tr>
          </tbody>
        </table>
      </div>
    </CardContent>
  </Card>

  <Dialog :open="!!bindRow" @update:open="closeBind">
    <DialogContent v-if="bindRow" class="max-w-md" data-testid="pki-trust-bind-dialog">
      <DialogHeader>
        <DialogTitle class="text-base">Organisation of this CA</DialogTitle>
        <DialogDescription class="text-xs break-all">{{ bindRow.subject }}</DialogDescription>
      </DialogHeader>
      <div class="space-y-2">
        <NativeSelect v-model="bindTarget" size="sm" aria-label="Organisation" data-testid="pki-trust-bind-target" :disabled="binding">
          <NativeSelectOption value="">{{ PLATFORM_TRUST_LABEL }}</NativeSelectOption>
          <NativeSelectOption v-for="[id, name] in organizationChoices" :key="id" :value="id">{{ name }}</NativeSelectOption>
          <NativeSelectOption v-if="bindRow.organizationId && !organizations[bindRow.organizationId]" :value="bindRow.organizationId">{{ bindRow.organizationId }}</NativeSelectOption>
        </NativeSelect>
        <p class="text-xs text-muted-foreground">
          Bound to an organisation, its certificates authenticate and map only to that organisation's client PCs and members. The change is audited.
        </p>
        <p v-if="bindError" class="text-xs text-destructive" role="alert" data-testid="pki-trust-bind-error">{{ bindError }}</p>
      </div>
      <DialogFooter>
        <Button size="sm" variant="outline" class="text-xs" :disabled="binding" @click="bindRow = null">Cancel</Button>
        <Button
          size="sm" class="text-xs"
          :disabled="binding || (bindTarget || null) === bindRow.organizationId"
          data-testid="pki-trust-bind-submit"
          @click="submitBind"
        >
          Save
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
  <ConfirmActionDialog v-bind="confirmDialog.props.value" @confirm="confirmDialog.confirm" @update:open="confirmDialog.setOpen" />
</template>
