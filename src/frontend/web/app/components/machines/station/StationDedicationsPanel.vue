<script setup lang="ts">
/**
 * Who is dedicated to one station: direct dedications per technology (assign / unassign), the
 * technological groups that cover it automatically, and what it inherits from its machine groups.
 * Shared by the station page ("Coverage" tab) and the station quick view.
 *
 * Props: machine; active (load only while shown: the quick view passes its tab state).
 * Emits `refresh` after an assignment changed.
 * The user and group pickers are station-independent and are fetched once per mounted panel.
 */
import { apiV1 } from '~/utils/apiV1'
import { enumLabel } from '~/utils/enumLabels'
import { computed, ref, watch } from 'vue'
import { Check, RefreshCw, Trash2, Users } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Label } from '~/components/ui/label'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import PageSection from '~/components/common/PageSection.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import { useDedications } from '~/composables/useDedications'
import type { MachineDedications } from '~/types/maintenance'
import { asFetchError } from '~/utils/fetchError'

const props = withDefaults(defineProps<{ machine?: any | null; active?: boolean }>(), { machine: null, active: true })
const emit = defineEmits<{ refresh: [] }>()

const { fetchMachineDedications, dedicateToMachine, removeMachineDedication } = useDedications()

const data = ref<MachineDedications | null>(null)
const loading = ref(false)
const targetType = ref<'person' | 'group'>('person')
const selectedUserId = ref('')
const selectedGroupId = ref('')
const selectedTechnology = ref('General')
const submitting = ref(false)
const feedback = ref<{ ok: boolean; text: string } | null>(null)
const users = ref<any[]>([])
const groups = ref<any[]>([])

const machineKey = computed(() => String(props.machine?.id || props.machine?.customIdentifier || ''))
/** Station the dedications were last loaded for; `null` = stale. */
let loadedFor: string | null = null

const technologies = computed(() => {
  const set = new Set<string>(['General', 'Controls', 'Mechanical'])
  data.value?.technologies?.forEach(t => set.add(t))
  return Array.from(set)
})

const load = async () => {
  const id = machineKey.value
  if (!id) return
  loadedFor = id
  loading.value = true
  const needPickers = users.value.length === 0 && groups.value.length === 0
  try {
    const [deds, usersRes, groupsRes] = await Promise.all([
      fetchMachineDedications(id).catch(() => null),
      needPickers
        ? $fetch<{ success: boolean; users: any[] }>('/api/users').catch(() => ({ success: false, users: [] }))
        : Promise.resolve(null),
      needPickers ? apiV1<any[]>('Delegation/groups').catch(() => []) : Promise.resolve(null)
    ])
    if (loadedFor !== id) return
    data.value = deds
    if (usersRes) users.value = usersRes.users || []
    if (groupsRes) groups.value = Array.isArray(groupsRes) ? groupsRes : []
  } catch (err) {
    console.error('Failed to load dedications', err)
  } finally {
    loading.value = false
  }
}

watch([machineKey, () => props.active], ([key, active]) => {
  if (!key) {
    loadedFor = null
    data.value = null
    return
  }
  if (active && loadedFor !== key) {
    feedback.value = null
    void load()
  }
}, { immediate: true })

const assign = async () => {
  const id = machineKey.value
  if (!id) return
  submitting.value = true
  feedback.value = null
  try {
    if (targetType.value === 'person') {
      const user = users.value.find(u => u.id === selectedUserId.value)
      if (!user) return
      await dedicateToMachine(id, 'person', user.id, user.name || user.email, user.email, selectedTechnology.value)
      feedback.value = { ok: true, text: `Dedicated ${user.name || user.email} (${selectedTechnology.value}) to this machine successfully.` }
    } else {
      const group = groups.value.find(g => g.id === selectedGroupId.value)
      if (!group) return
      await dedicateToMachine(id, 'group', group.id, group.name, undefined, selectedTechnology.value)
      feedback.value = { ok: true, text: `Dedicated maintenance group ${group.name} (${selectedTechnology.value}) to this machine successfully.` }
    }
    await load()
    emit('refresh')
  } catch (caught) {
    feedback.value = { ok: false, text: asFetchError(caught)?.message || 'Failed to assign dedication.' }
  } finally {
    submitting.value = false
  }
}

const unassign = async (targetId?: string, technology?: string) => {
  const id = machineKey.value
  if (!id) return
  loading.value = true
  try {
    await removeMachineDedication(id, { targetId, technology })
    feedback.value = { ok: true, text: 'Machine dedication removed.' }
    await load()
    emit('refresh')
  } catch (caught) {
    feedback.value = { ok: false, text: asFetchError(caught)?.message || 'Failed to remove dedication.' }
  } finally {
    loading.value = false
  }
}

const directKind = computed(() => {
  const d = data.value
  if (d?.directDedications?.some(x => x.targetType === 'person') || d?.dedicatedPerson) return 'Direct Specialist'
  if (d?.directDedications?.some(x => x.targetType === 'group') || d?.dedicatedGroup) return 'Direct Group'
  return 'Not Assigned'
})
</script>

<template>
  <div class="space-y-4" data-testid="station-dedications">
    <p v-if="loading && !data" class="py-8 text-center text-sm text-muted-foreground" role="status">Loading dedications…</p>

    <template v-else>
      <PageSection title="Current Machine Dedication" flush>
        <template #actions>
          <StatusBadge :tone="directKind === 'Not Assigned' ? 'neutral' : 'ok'" :label="directKind" />
        </template>

        <div class="px-4 py-2.5 border-b border-border flex flex-wrap items-center gap-x-2 gap-y-1 text-[13px]">
          <span class="text-muted-foreground">Technologies of this station</span>
          <span v-for="tech in data?.technologies || []" :key="tech" class="rounded-md border border-border px-1.5 py-0.5 text-xs">{{ tech }}</span>
          <span v-if="!data?.technologies?.length" class="text-muted-foreground">—</span>
        </div>

        <ul v-if="data?.directDedications?.length" class="divide-y divide-border">
          <li
            v-for="ded in data.directDedications"
            :key="ded.id || `${ded.targetId}_${ded.technology}`"
            class="px-4 py-2.5 flex flex-wrap items-center justify-between gap-3"
          >
            <div class="min-w-0">
              <div class="flex flex-wrap items-center gap-x-2 gap-y-1 text-sm">
                <Users v-if="ded.targetType === 'group'" class="size-3.5 text-muted-foreground" aria-hidden="true" />
                <EntityLink v-if="ded.targetType !== 'group'" kind="user" :id="ded.targetId" :label="ded.targetName" plain class="font-medium" />
                <span v-else class="font-medium">{{ ded.targetName }}</span>
                <span class="rounded-md border border-border px-1.5 py-0.5 text-xs">{{ ded.technology }}</span>
                <StatusBadge v-if="ded.isGroupMemberOverride" tone="warn" label="Group Member Override" />
              </div>
              <p class="text-xs text-muted-foreground mt-0.5">{{ ded.targetEmail || (ded.targetType === 'group' ? 'Maintenance group' : ded.targetId) }}</p>
              <p v-if="ded.isGroupMemberOverride" class="text-xs text-amber-800 dark:text-amber-300 mt-1">
                Direct assignment supersedes '{{ ded.overriddenGroupName }}' group dedication for {{ ded.technology }} on this machine.
              </p>
            </div>
            <Button variant="outline" size="sm" class="h-8 text-xs gap-1.5 cursor-pointer shrink-0" @click="unassign(ded.targetId, ded.technology)">
              <Trash2 class="size-3.5" />
              Unassign
            </Button>
          </li>
        </ul>

        <!-- Single dedicated person (payloads without the per-technology list) -->
        <div v-else-if="data?.dedicatedPerson" class="px-4 py-2.5 flex flex-wrap items-center justify-between gap-3">
          <div class="min-w-0">
            <div class="flex flex-wrap items-center gap-x-2 gap-y-1 text-sm">
              <EntityLink kind="user" :id="data.dedicatedPerson.userId" :label="data.dedicatedPerson.userName" plain class="font-medium" />
              <span class="rounded-md border border-border px-1.5 py-0.5 text-xs">{{ data.dedicatedPerson.technology || 'General' }}</span>
              <StatusBadge v-if="data.dedicatedPerson.isGroupMemberOverride" tone="warn" label="Group Member Override" />
            </div>
            <p class="text-xs text-muted-foreground mt-0.5">{{ data.dedicatedPerson.email || data.dedicatedPerson.userId }}</p>
            <p v-if="data.dedicatedPerson.isGroupMemberOverride" class="text-xs text-amber-800 dark:text-amber-300 mt-1">
              Direct assignment supersedes '{{ data.dedicatedPerson.overriddenGroupName }}' group dedication on this machine.
            </p>
          </div>
          <Button variant="outline" size="sm" class="h-8 text-xs gap-1.5 cursor-pointer shrink-0" @click="unassign()">
            <Trash2 class="size-3.5" />
            Unassign
          </Button>
        </div>

        <p v-else class="px-4 py-5 text-sm text-muted-foreground">
          Nobody is dedicated directly. Assign a person or group per technology below, or rely on the automatic group coverage.
        </p>
      </PageSection>

      <PageSection title="Dedicate to Machine">
        <form class="space-y-3 max-w-xl" @submit.prevent="assign">
          <div class="flex flex-wrap items-end gap-3">
            <div class="space-y-1.5">
              <Label class="block text-xs text-muted-foreground">Assign a</Label>
              <SegmentedControl v-model="targetType" aria-label="Dedication target" :options="[{ value: 'person', label: 'Person' }, { value: 'group', label: 'Group' }]" />
            </div>
            <div class="space-y-1.5 flex-1 min-w-40">
              <Label class="text-xs text-muted-foreground">Technology scope</Label>
              <SearchableSelect
                v-model="selectedTechnology"
                aria-label="Technology Scope"
                :options="technologies.map(tech => ({ id: tech, label: tech === 'General' ? 'General (whole machine)' : tech }))"
                size="sm"
              />
            </div>
          </div>
          <div v-if="targetType === 'person'" class="space-y-1.5">
            <Label class="text-xs text-muted-foreground">Specialist / engineer</Label>
            <SearchableSelect
              v-model="selectedUserId"
              aria-label="Select Specialist / Engineer"
              :options="users.map(u => ({ id: u.id, label: u.name || u.email, sublabel: u.role || undefined }))"
              placeholder="Choose a technician or engineer"
              size="sm"
            />
          </div>
          <div v-else class="space-y-1.5">
            <Label class="text-xs text-muted-foreground">Maintenance group</Label>
            <SearchableSelect
              v-model="selectedGroupId"
              aria-label="Select Maintenance Group"
              :options="groups.map(g => ({ id: g.id, label: g.name, sublabel: g.discipline || undefined }))"
              placeholder="Choose a maintenance team"
              size="sm"
            />
          </div>
          <Button type="submit" :disabled="submitting || (targetType === 'person' ? !selectedUserId : !selectedGroupId)" class="h-9 text-sm gap-2 cursor-pointer">
            <RefreshCw v-if="submitting" class="size-3.5 animate-spin" />
            <Check v-else class="size-3.5" />
            <span>Assign Dedication ({{ selectedTechnology }})</span>
          </Button>
          <p
            v-if="feedback"
            role="status"
            class="text-sm rounded-md border px-3 py-2"
            :class="feedback.ok ? 'border-emerald-600/30 bg-emerald-500/10 text-emerald-800 dark:text-emerald-300' : 'border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300'"
          >{{ feedback.text }}</p>
        </form>
      </PageSection>

      <PageSection
        title="Technological Groups (Auto Coverage)"
        :description="`Teams that cover this station through its technology (${machine?.machineType || 'General'}). A dedicated member of a group supersedes the group.`"
        flush
      >
        <ul v-if="data?.technologicalGroupDedications?.length" class="divide-y divide-border">
          <li v-for="tg in data.technologicalGroupDedications" :key="tg.groupId" class="px-4 py-2.5 flex flex-wrap items-start justify-between gap-3">
            <div class="min-w-0">
              <div class="flex flex-wrap items-center gap-2 text-sm">
                <NuxtLink :to="`/dashboard/personnel-groups/${tg.groupId}`" class="font-medium hover:underline">{{ tg.groupName }}</NuxtLink>
                <span class="rounded-md border border-border px-1.5 py-0.5 text-xs">{{ tg.technology }}</span>
              </div>
              <p class="text-xs text-muted-foreground mt-0.5">
                <template v-if="tg.isSuperseded">Dedicated member <strong class="text-foreground font-medium">{{ tg.supersededByUserName }}</strong> supersedes this group on this machine.</template>
                <template v-else>Active automatically: the machine runs {{ tg.technology }} technology.</template>
              </p>
            </div>
            <StatusBadge :tone="tg.isSuperseded ? 'warn' : 'ok'" :label="tg.isSuperseded ? 'Superseded' : 'Active'" />
          </li>
        </ul>
        <p v-else class="px-4 py-5 text-sm text-muted-foreground">No technological group matches this station's configuration.</p>
      </PageSection>

      <PageSection v-if="data?.inheritedDedications?.length" title="Inherited Dedications (Hierarchy)" description="From the machine groups this station belongs to." flush>
        <ul class="divide-y divide-border">
          <li v-for="inh in data.inheritedDedications" :key="inh.machineGroupId" class="px-4 py-2.5 flex flex-wrap items-center justify-between gap-3 text-sm">
            <div class="min-w-0">
              <NuxtLink :to="`/dashboard/machine-groups/${inh.machineGroupId}`" class="font-medium hover:underline">{{ inh.machineGroupName }}</NuxtLink>
              <span class="ml-2 text-xs text-muted-foreground">{{ enumLabel(inh.groupType) }}</span>
            </div>
            <span class="text-[13px]">{{ inh.dedicatedPerson?.userName || inh.dedicatedGroup?.groupName }}</span>
          </li>
        </ul>
      </PageSection>
    </template>
  </div>
</template>
