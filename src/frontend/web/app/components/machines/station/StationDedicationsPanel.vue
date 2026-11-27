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
import { useAppI18n } from '~/composables/useAppI18n'

const props = withDefaults(defineProps<{ machine?: any | null; active?: boolean }>(), { machine: null, active: true })
const emit = defineEmits<{ refresh: [] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const { fetchMachineDedications, dedicateToMachine, removeMachineDedication } = useDedications()

const data = ref<MachineDedications | null>(null)
const loading = ref(false)
const targetType = ref<'person' | 'group'>('person')
const selectedUserId = ref('')
const selectedGroupId = ref('')
const selectedTechnology = ref('General')
const submitting = ref(false)
/**
 * The last change's outcome, turned into a sentence where it is shown (so it follows a language switch): a success
 * names what was done, a failure carries the server's message or the generic one.
 */
type Feedback =
  | { ok: true; kind: 'person' | 'group'; name: string; technology: string }
  | { ok: true; kind: 'removed' }
  | { ok: false; kind: 'assign' | 'remove'; message: string }
const feedback = ref<Feedback | null>(null)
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
      feedback.value = { ok: true, kind: 'person', name: user.name || user.email, technology: selectedTechnology.value }
    } else {
      const group = groups.value.find(g => g.id === selectedGroupId.value)
      if (!group) return
      await dedicateToMachine(id, 'group', group.id, group.name, undefined, selectedTechnology.value)
      feedback.value = { ok: true, kind: 'group', name: group.name, technology: selectedTechnology.value }
    }
    await load()
    emit('refresh')
  } catch (caught) {
    feedback.value = { ok: false, kind: 'assign', message: asFetchError(caught)?.message || '' }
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
    feedback.value = { ok: true, kind: 'removed' }
    await load()
    emit('refresh')
  } catch (caught) {
    feedback.value = { ok: false, kind: 'remove', message: asFetchError(caught)?.message || '' }
  } finally {
    loading.value = false
  }
}

const directKind = computed<'person' | 'group' | 'none'>(() => {
  const d = data.value
  if (d?.directDedications?.some(x => x.targetType === 'person') || d?.dedicatedPerson) return 'person'
  if (d?.directDedications?.some(x => x.targetType === 'group') || d?.dedicatedGroup) return 'group'
  return 'none'
})

const feedbackText = computed(() => {
  const f = feedback.value
  if (!f) return ''
  if (!f.ok) return f.message || t(f.kind === 'assign' ? 'machines.dedications.assignFailed' : 'machines.dedications.removeFailed')
  if (f.kind === 'removed') return t('machines.dedications.removed')
  return t(f.kind === 'person' ? 'machines.dedications.assignedPerson' : 'machines.dedications.assignedGroup', { name: f.name, technology: technologyLabel(f.technology) })
})

/** The built-in technology scopes are words of this UI; a technology the server sends is shown as sent. */
const BUILT_IN_TECHNOLOGIES = ['General', 'Controls', 'Mechanical'] as const
function technologyLabel(tech: string | null | undefined): string {
  const value = tech || 'General'
  return (BUILT_IN_TECHNOLOGIES as readonly string[]).includes(value) ? t(`machines.dedications.technology.${value as typeof BUILT_IN_TECHNOLOGIES[number]}`) : value
}
</script>

<template>
  <div class="space-y-4" data-testid="station-dedications">
    <p v-if="loading && !data" class="py-8 text-center text-sm text-muted-foreground" role="status">{{ t('machines.dedications.loading') }}</p>

    <template v-else>
      <PageSection :title="t('machines.dedications.currentTitle')" flush>
        <template #actions>
          <StatusBadge :tone="directKind === 'none' ? 'neutral' : 'ok'" :label="t(`machines.dedications.kind.${directKind}`)" />
        </template>

        <div class="px-4 py-2.5 border-b border-border flex flex-wrap items-center gap-x-2 gap-y-1 text-[13px]">
          <span class="text-muted-foreground">{{ t('machines.dedications.technologies') }}</span>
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
                <span class="rounded-md border border-border px-1.5 py-0.5 text-xs">{{ technologyLabel(ded.technology) }}</span>
                <StatusBadge v-if="ded.isGroupMemberOverride" tone="warn" :label="t('machines.dedications.groupMemberOverride')" />
              </div>
              <p class="text-xs text-muted-foreground mt-0.5">{{ ded.targetEmail || (ded.targetType === 'group' ? t('machines.dedications.maintenanceGroup') : ded.targetId) }}</p>
              <p v-if="ded.isGroupMemberOverride" class="text-xs text-amber-800 dark:text-amber-300 mt-1">
                {{ t('machines.dedications.supersedesFor', { group: ded.overriddenGroupName, technology: technologyLabel(ded.technology) }) }}
              </p>
            </div>
            <Button variant="outline" size="sm" class="h-8 text-xs gap-1.5 cursor-pointer shrink-0" @click="unassign(ded.targetId, ded.technology)">
              <Trash2 class="size-3.5" />
              {{ t('machines.dedications.unassign') }}
            </Button>
          </li>
        </ul>

        <!-- Single dedicated person (payloads without the per-technology list) -->
        <div v-else-if="data?.dedicatedPerson" class="px-4 py-2.5 flex flex-wrap items-center justify-between gap-3">
          <div class="min-w-0">
            <div class="flex flex-wrap items-center gap-x-2 gap-y-1 text-sm">
              <EntityLink kind="user" :id="data.dedicatedPerson.userId" :label="data.dedicatedPerson.userName" plain class="font-medium" />
              <span class="rounded-md border border-border px-1.5 py-0.5 text-xs">{{ technologyLabel(data.dedicatedPerson.technology) }}</span>
              <StatusBadge v-if="data.dedicatedPerson.isGroupMemberOverride" tone="warn" :label="t('machines.dedications.groupMemberOverride')" />
            </div>
            <p class="text-xs text-muted-foreground mt-0.5">{{ data.dedicatedPerson.email || data.dedicatedPerson.userId }}</p>
            <p v-if="data.dedicatedPerson.isGroupMemberOverride" class="text-xs text-amber-800 dark:text-amber-300 mt-1">
              {{ t('machines.dedications.supersedes', { group: data.dedicatedPerson.overriddenGroupName }) }}
            </p>
          </div>
          <Button variant="outline" size="sm" class="h-8 text-xs gap-1.5 cursor-pointer shrink-0" @click="unassign()">
            <Trash2 class="size-3.5" />
            {{ t('machines.dedications.unassign') }}
          </Button>
        </div>

        <p v-else class="px-4 py-5 text-sm text-muted-foreground">
          {{ t('machines.dedications.nobody') }}
        </p>
      </PageSection>

      <PageSection :title="t('machines.dedications.dedicateTitle')">
        <form class="space-y-3 max-w-xl" @submit.prevent="assign">
          <div class="flex flex-wrap items-end gap-3">
            <div class="space-y-1.5">
              <Label class="block text-xs text-muted-foreground">{{ t('machines.dedications.assignA') }}</Label>
              <SegmentedControl v-model="targetType" :aria-label="t('machines.dedications.target')" :options="[{ value: 'person', label: t('machines.dedications.person') }, { value: 'group', label: t('machines.dedications.group') }]" />
            </div>
            <div class="space-y-1.5 flex-1 min-w-40">
              <Label class="text-xs text-muted-foreground">{{ t('machines.dedications.technologyScope') }}</Label>
              <SearchableSelect
                v-model="selectedTechnology"
                :aria-label="t('machines.dedications.technologyScopeLabel')"
                :options="technologies.map(tech => ({ id: tech, label: tech === 'General' ? t('machines.dedications.generalWholeMachine') : technologyLabel(tech) }))"
                size="sm"
              />
            </div>
          </div>
          <div v-if="targetType === 'person'" class="space-y-1.5">
            <Label class="text-xs text-muted-foreground">{{ t('machines.dedications.specialist') }}</Label>
            <SearchableSelect
              v-model="selectedUserId"
              :aria-label="t('machines.dedications.specialistLabel')"
              :options="users.map(u => ({ id: u.id, label: u.name || u.email, sublabel: u.role || undefined }))"
              :placeholder="t('machines.dedications.specialistPlaceholder')"
              size="sm"
            />
          </div>
          <div v-else class="space-y-1.5">
            <Label class="text-xs text-muted-foreground">{{ t('machines.dedications.maintenanceGroup') }}</Label>
            <SearchableSelect
              v-model="selectedGroupId"
              :aria-label="t('machines.dedications.groupLabel')"
              :options="groups.map(g => ({ id: g.id, label: g.name, sublabel: g.discipline || undefined }))"
              :placeholder="t('machines.dedications.groupPlaceholder')"
              size="sm"
            />
          </div>
          <Button type="submit" :disabled="submitting || (targetType === 'person' ? !selectedUserId : !selectedGroupId)" class="h-9 text-sm gap-2 cursor-pointer">
            <RefreshCw v-if="submitting" class="size-3.5 animate-spin" />
            <Check v-else class="size-3.5" />
            <span>{{ t('machines.dedications.assign', { technology: technologyLabel(selectedTechnology) }) }}</span>
          </Button>
          <p
            v-if="feedback"
            role="status"
            class="text-sm rounded-md border px-3 py-2"
            :class="feedback.ok ? 'border-emerald-600/30 bg-emerald-500/10 text-emerald-800 dark:text-emerald-300' : 'border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300'"
          >{{ feedbackText }}</p>
        </form>
      </PageSection>

      <PageSection
        :title="t('machines.dedications.techGroupsTitle')"
        :description="t('machines.dedications.techGroupsDescription', { technology: machine?.machineType || technologyLabel('General') })"
        flush
      >
        <ul v-if="data?.technologicalGroupDedications?.length" class="divide-y divide-border">
          <li v-for="tg in data.technologicalGroupDedications" :key="tg.groupId" class="px-4 py-2.5 flex flex-wrap items-start justify-between gap-3">
            <div class="min-w-0">
              <div class="flex flex-wrap items-center gap-2 text-sm">
                <NuxtLink :to="`/dashboard/personnel-groups/${tg.groupId}`" class="font-medium hover:underline">{{ tg.groupName }}</NuxtLink>
                <span class="rounded-md border border-border px-1.5 py-0.5 text-xs">{{ technologyLabel(tg.technology) }}</span>
              </div>
              <p class="text-xs text-muted-foreground mt-0.5">
                <template v-if="tg.isSuperseded">{{ t('machines.dedications.supersededBy', { name: tg.supersededByUserName }) }}</template>
                <template v-else>{{ t('machines.dedications.activeAuto', { technology: technologyLabel(tg.technology) }) }}</template>
              </p>
            </div>
            <StatusBadge :tone="tg.isSuperseded ? 'warn' : 'ok'" :label="tg.isSuperseded ? t('machines.dedications.superseded') : t('machines.dedications.active')" />
          </li>
        </ul>
        <p v-else class="px-4 py-5 text-sm text-muted-foreground">{{ t('machines.dedications.noTechGroup') }}</p>
      </PageSection>

      <PageSection v-if="data?.inheritedDedications?.length" :title="t('machines.dedications.inheritedTitle')" :description="t('machines.dedications.inheritedDescription')" flush>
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
