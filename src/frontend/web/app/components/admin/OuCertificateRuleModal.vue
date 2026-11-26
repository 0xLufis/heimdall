<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, watch, onMounted } from 'vue'
import {
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
  DialogDescription,
  DialogFooter
} from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { KeyRoundIcon, CheckIcon } from 'lucide-vue-next'
import { fetchErrorMessage } from '~/utils/fetchError'

const props = defineProps<{
  open: boolean
  ruleToEdit?: {
    id?: string
    ouPath: string
    profileName: string
    validityYears: number
    autoEnroll: boolean
    keyAlgorithm: string
  } | null
}>()

const emit = defineEmits<{
  (e: 'close'): void
  (e: 'saved', rule: any): void
}>()

const ouPath = ref('')
const profileName = ref('')
const validityYears = ref(2)
const autoEnroll = ref(true)
const keyAlgorithm = ref('RSA-2048')
const saving = ref(false)
const errorMessage = ref('')

watch(
  () => props.ruleToEdit,
  (val) => {
    if (val) {
      ouPath.value = val.ouPath || ''
      profileName.value = val.profileName || ''
      validityYears.value = val.validityYears || 2
      autoEnroll.value = val.autoEnroll !== false
      keyAlgorithm.value = val.keyAlgorithm || 'RSA-2048'
    } else {
      ouPath.value = ''
      profileName.value = ''
      validityYears.value = 2
      autoEnroll.value = true
      keyAlgorithm.value = 'RSA-2048'
    }
  },
  { immediate: true }
)

// Suggestions: the directory's OUs (`/api/v1/activedirectory/ous`). None when the directory has none or
// cannot be read; the path can always be typed. It used to suggest five invented factory OUs.
const sampleOus = ref<string[]>([])

onMounted(async () => {
  try {
    const ous = await apiV1<any[]>('/api/v1/activedirectory/ous')
    if (Array.isArray(ous)) {
      const paths = ous.map((o: any) => o.ouPath || o.path || o.dn).filter((p: unknown): p is string => typeof p === 'string' && p.length > 0)
      sampleOus.value = Array.from(new Set(paths)).slice(0, 12)
    }
  } catch {
    // No suggestions; the OU path is typed.
  }
})

/** Returns the OU name at `depth` (0 = leaf) of a distinguished-name path, without the `OU=` prefix. */
function ouSegment(path: string, depth: number): string | undefined {
  return path.split(',')[depth]?.replace('OU=', '')
}

function selectSampleOu(path: string) {
  ouPath.value = path
  if (!profileName.value) {
    const ouName = ouSegment(path, 0) ?? ''
    profileName.value = `${ouName}-mTLS-Profile`
  }
}

async function saveRule() {
  if (!ouPath.value.trim() || !profileName.value.trim()) {
    errorMessage.value = 'Both OU Path and Profile Name are required.'
    return
  }

  saving.value = true
  errorMessage.value = ''

  try {
    const payload = {
      id: props.ruleToEdit?.id,
      ouPath: ouPath.value.trim(),
      profileName: profileName.value.trim(),
      validityYears: validityYears.value,
      autoEnroll: autoEnroll.value,
      keyAlgorithm: keyAlgorithm.value
    }

    // One write; a refusal is shown, not sent again through another route.
    const result = await apiV1('certificatemanagement/ou-rules', {
      method: 'POST',
      body: payload
    })

    emit('saved', result)
    emit('close')
  } catch (caught) {
    errorMessage.value = fetchErrorMessage(caught, 'Failed to save OU rule.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="(val: boolean) => { if (!val) emit('close') }">
    <DialogContent class="max-w-lg bg-card border-border text-foreground">
      <DialogHeader>
        <DialogTitle class="flex items-center gap-2 text-base text-indigo-600 dark:text-indigo-400">
          <KeyRoundIcon class="h-5 w-5" />
          {{ ruleToEdit ? 'Edit Active Directory Certificate Enrollment Policy' : 'Configure Active Directory Certificate Enrollment Policy' }}
        </DialogTitle>
        <DialogDescription class="text-xs text-muted-foreground">
          Automatically enroll and issue mTLS client certificates whenever hosts in this Active Directory OU are
          discovered.
        </DialogDescription>
      </DialogHeader>

      <div class="space-y-4 py-2">
        <div v-if="errorMessage" class="p-2.5 rounded bg-rose-500/15 border border-rose-500/30 text-rose-700 dark:text-rose-300 text-xs">
          {{ errorMessage }}
        </div>

        <div>
          <label class="text-xs font-medium text-muted-foreground">Active Directory OU Path (Distinguished Name)</label>
          <Input aria-label="Active Directory OU Path (Distinguished Name)" v-model="ouPath" placeholder="e.g. OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp"
                 class="mt-1 bg-background border-border text-foreground text-xs font-mono" />
          <div v-if="sampleOus.length" class="mt-2 flex flex-wrap gap-1.5" data-testid="ou-suggestions">
            <button v-for="p in sampleOus" :key="p" type="button" @click="selectSampleOu(p)"
                    class="text-2xs px-2 py-0.5 rounded bg-muted hover:bg-muted/80 border border-border/50 text-foreground transition-colors">
              {{ ouSegment(p, 0) }} ({{ ouSegment(p, 1) }})
            </button>
          </div>
        </div>

        <div>
          <label class="text-xs font-medium text-muted-foreground">Certificate Profile Name</label>
          <Input aria-label="Certificate Profile Name" v-model="profileName" placeholder="e.g. High-Assurance-Robotics-mTLS"
                 class="mt-1 bg-background border-border text-foreground text-sm" />
        </div>

        <div class="grid grid-cols-2 gap-4">
          <div>
            <label class="text-xs font-medium text-muted-foreground">Validity (Years)</label>
            <Input aria-label="Validity (Years)" type="number" min="1" max="10" v-model.number="validityYears"
                   class="mt-1 bg-background border-border text-foreground text-sm" />
          </div>

          <div>
            <label class="text-xs font-medium text-muted-foreground">Cryptographic Algorithm</label>
            <SegmentedControl
              v-model="keyAlgorithm"
              aria-label="Cryptographic Algorithm"
              :options="[{ value: 'RSA-2048', label: 'RSA-2048' }, { value: 'RSA-4096', label: 'RSA-4096' }, { value: 'ECDSA-P256', label: 'ECDSA-P256' }, { value: 'ECDSA-P384', label: 'ECDSA-P384' }]"
              block
              class="mt-1"
            />
          </div>
        </div>

        <div class="flex items-center justify-between p-3 rounded-lg border border-border bg-muted/30">
          <div>
            <div class="text-xs font-medium text-foreground">Auto-Enroll Upon Discovery</div>
            <div class="text-2xs text-muted-foreground">Issue certificate automatically when edge host imports from this OU
            </div>
          </div>
          <input type="checkbox" v-model="autoEnroll" aria-label="Issue certificate automatically"
                 class="h-4 w-4 rounded border-input bg-background text-indigo-600 focus:ring-indigo-500" />
        </div>
      </div>

      <DialogFooter class="flex items-center justify-between border-t border-border pt-3">
        <Button variant="ghost" size="sm" @click="emit('close')" class="text-muted-foreground hover:text-foreground">
          Dismiss
        </Button>
        <Button size="sm" class="bg-indigo-600 hover:bg-indigo-500 text-white"
                :disabled="saving || !ouPath || !profileName" @click="saveRule">
          <CheckIcon class="h-4 w-4 mr-1.5" />
          {{ saving ? 'Saving Rule...' : 'Commit Policy Rule' }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
