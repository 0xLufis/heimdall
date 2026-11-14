<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import {
  FolderTree, Plus, X, Layers, Cpu, Sparkles, Building2, Check
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import { toast } from 'vue-sonner'
import type { MachineGroup, MachineGroupType } from '~/types/maintenance'
import MachineGroupTreeNode from '~/components/tickets/MachineGroupTreeNode.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { useAuthSession } from '~/composables/useAuthSession'
import { isPlatformAdminRole } from '~/utils/roles'
import {
  MACHINE_GROUP_TYPES,
  groupChildrenByParent,
  rootMachineGroups,
  machineGroupSubtreeIds,
  machineTypeOptions
} from '~/utils/machineGroupTree'
import { asFetchError } from '~/utils/fetchError'
import { useInitialLoad } from '~/composables/useInitialLoad'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'

withDefaults(defineProps<{
  isModal?: boolean
}>(), {
  isModal: false
})

const emit = defineEmits<{
  (e: 'close'): void
  (e: 'groupSelected', groupId: string): void
}>()

/** A machine as the member picker needs it (GET /api/machines). */
interface MachineOption {
  id: string
  name?: string
  customIdentifier?: string
  machineType?: string | null
}

interface OrganizationOption {
  id: string
  name: string
}

const groups = ref<MachineGroup[]>([])
const machines = ref<MachineOption[]>([])
const organizations = ref<OrganizationOption[]>([])
const isLoading = ref(false)
const loadError = ref<string | null>(null)
const isSaving = ref(false)
const selectedGroupId = ref<string | null>(null)
const isCreating = ref(false)
const isEditing = ref(false)
const memberSearch = ref('')

const { userRole } = useAuthSession()
// Only platform administrators may move a group to another organisation; the backend ignores the
// field for everyone else (MachineGroupController keeps the caller's active organisation).
const canChooseOrganization = computed(() => isPlatformAdminRole(userRole.value))

interface GroupForm {
  name: string
  description: string
  parentId: string | null
  groupType: MachineGroupType | ''
  machineTypes: string[]
  machineIds: string[]
  organizationId: string | null
  color: string
  leadEngineerName: string
}

const emptyForm = (parentId: string | null = null): GroupForm => ({
  name: '',
  description: '',
  parentId,
  groupType: '',
  machineTypes: [],
  machineIds: [],
  organizationId: null,
  color: 'indigo',
  leadEngineerName: ''
})

const form = ref<GroupForm>(emptyForm())

async function fetchGroups() {
  isLoading.value = true
  try {
    const data = await $fetch<MachineGroup[]>('/api/machine-groups')
    groups.value = Array.isArray(data) ? data : []
    loadError.value = null
  } catch (caught) {
    const err = asFetchError(caught)
    console.error('Failed to load machine groups', caught)
    // Keep the last list; an empty tree would read as "no groups configured".
    loadError.value = err?.data?.message || err?.statusMessage || err?.message || 'Machine groups could not be loaded'
  } finally {
    isLoading.value = false
  }
}

/** Machines (member picker, machine types) and organisations (owner picker); optional, never block the tree. */
async function fetchReferenceData() {
  const [machineList, orgList] = await Promise.all([
    $fetch<MachineOption[]>('/api/machines').catch(() => []),
    $fetch<any>('/api/organizations').catch(() => [])
  ])
  machines.value = Array.isArray(machineList) ? machineList : []
  const orgs = Array.isArray(orgList) ? orgList : (orgList?.organizations ?? [])
  organizations.value = orgs.map((o: any) => ({ id: String(o.id), name: String(o.name ?? o.slug ?? o.id) }))
}

// Skeleton stats and tree in the server render and until the first group load settles (success or
// failure, so the error and the empty state still show); saves reload with the tree kept on screen.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad(() => groups.value.length > 0)

onMounted(() => {
  trackInitialLoad(fetchGroups())
  fetchReferenceData()
})

const childrenByParent = computed(() => groupChildrenByParent(groups.value))
const rootGroups = computed(() => rootMachineGroups(groups.value))

// A group cannot be moved under itself or one of its own sub-groups (that would detach the branch).
const parentOptions = computed(() => {
  const excluded = machineGroupSubtreeIds(groups.value, isEditing.value ? selectedGroupId.value : null)
  return groups.value.filter(g => !excluded.has(g.id))
})

const availableMachineTypes = computed(() => machineTypeOptions(machines.value, groups.value))

const machineLabel = (m: MachineOption) => m.customIdentifier && m.name && m.customIdentifier !== m.name
  ? `${m.customIdentifier} - ${m.name}`
  : (m.customIdentifier || m.name || m.id)

const filteredMachines = computed(() => {
  const q = memberSearch.value.trim().toLowerCase()
  const list = q
    ? machines.value.filter(m => machineLabel(m).toLowerCase().includes(q) || (m.machineType || '').toLowerCase().includes(q))
    : machines.value
  return [...list].sort((a, b) => machineLabel(a).localeCompare(machineLabel(b)))
})

const organizationName = (id: string | null | undefined) =>
  id ? (organizations.value.find(o => o.id === id)?.name ?? id) : 'Platform-managed'

function startCreate(parentId: string | null = null) {
  isCreating.value = true
  isEditing.value = false
  selectedGroupId.value = null
  memberSearch.value = ''
  form.value = emptyForm(parentId)
}

function startEdit(group: MachineGroup) {
  isEditing.value = true
  isCreating.value = false
  selectedGroupId.value = group.id
  memberSearch.value = ''
  form.value = {
    name: group.name,
    description: group.description || '',
    parentId: group.parentId || null,
    groupType: group.groupType || '',
    machineTypes: group.machineTypes ? [...group.machineTypes] : [],
    machineIds: group.machineIds ? [...group.machineIds] : [],
    organizationId: group.organizationId ?? null,
    color: group.color || 'indigo',
    leadEngineerName: group.leadEngineerName || ''
  }
  emit('groupSelected', group.id)
}

function toggleIn(list: string[], value: string) {
  const idx = list.indexOf(value)
  if (idx === -1) list.push(value)
  else list.splice(idx, 1)
}

async function saveGroup() {
  if (!form.value.name.trim() || isSaving.value) return

  isSaving.value = true
  const { groupType, organizationId, ...rest } = form.value
  const body = {
    ...rest,
    ...(groupType ? { groupType } : {}),
    ...(canChooseOrganization.value ? { organizationId } : {})
  }
  try {
    if (isCreating.value) {
      await $fetch('/api/machine-groups', { method: 'POST', body })
    } else if (isEditing.value && selectedGroupId.value) {
      await $fetch(`/api/machine-groups/${encodeURIComponent(selectedGroupId.value)}`, { method: 'PATCH', body })
    }
    toast.success(isCreating.value ? 'Machine group created' : 'Machine group saved')
    await fetchGroups()
    isCreating.value = false
    isEditing.value = false
  } catch (caught) {
    const err = asFetchError(caught)
    console.error('Failed to save machine group', caught)
    toast.error(err?.data?.message || err?.statusMessage || err?.message || 'Failed to save machine group')
  } finally {
    isSaving.value = false
  }
}

// Deleting asks first: sub-groups move up to the deleted group's parent.
const pendingDelete = ref<MachineGroup | null>(null)
const isDeleting = ref(false)
const pendingDeleteChildren = computed(() => pendingDelete.value ? (childrenByParent.value.get(pendingDelete.value.id)?.length ?? 0) : 0)

function requestDelete(group: MachineGroup) {
  pendingDelete.value = group
}

async function confirmDelete() {
  const group = pendingDelete.value
  if (!group || isDeleting.value) return
  isDeleting.value = true
  try {
    await $fetch(`/api/machine-groups/${encodeURIComponent(group.id)}`, { method: 'DELETE' })
    await fetchGroups()
    if (selectedGroupId.value === group.id) {
      selectedGroupId.value = null
      isEditing.value = false
    }
    toast.success('Machine group deleted')
    pendingDelete.value = null
  } catch (caught) {
    const err = asFetchError(caught)
    console.error('Failed to delete group', caught)
    toast.error(err?.data?.message || err?.statusMessage || err?.message || 'Failed to delete group')
  } finally {
    isDeleting.value = false
  }
}

const totalClustersCount = computed(() => {
  return groups.value.reduce((acc, g) => acc + (g.machineTypes?.length || 0), 0)
})

defineExpose({ startCreate, startEdit, requestDelete })
</script>

<template>
  <div class="space-y-4">
    <!-- Header Section (conditional if modal vs page) -->
    <div v-if="isModal" class="pb-4 border-b border-border flex flex-row items-center justify-between">
      <div class="flex items-center gap-3">
        <div class="p-2.5 rounded-xl bg-primary/10 text-primary border border-primary/20">
          <FolderTree class="h-6 w-6" />
        </div>
        <div>
          <h3 class="text-lg font-black uppercase tracking-tight text-foreground">
            Machine Groups & Envelope Hierarchy
          </h3>
          <p class="text-xs text-muted-foreground mt-0.5">
            Envelop machines in cells, lines, and plants with technology type clusters
          </p>
        </div>
      </div>
      <div class="flex items-center gap-2">
        <Button
          size="sm"
          class="bg-primary hover:bg-primary/90 text-primary-foreground font-bold gap-1.5 cursor-pointer"
          @click="startCreate(null)"
        >
          <Plus class="h-4 w-4" />
          Add Root Group
        </Button>
        <Button variant="ghost" size="icon" @click="emit('close')" class="text-muted-foreground hover:text-foreground rounded-xl cursor-pointer">
          <X class="h-5 w-5" />
        </Button>
      </div>
    </div>

    <!-- Quick Stats Bar when rendered on a Page -->
    <SkeletonStatTiles v-if="!isModal && showSkeleton" layout="compact" grid-class="grid-cols-2 sm:grid-cols-4 gap-3" />
    <div v-else-if="!isModal" class="grid grid-cols-2 sm:grid-cols-4 gap-3">
      <div class="p-3.5 rounded-2xl bg-card border border-border flex items-center gap-3">
        <div class="p-2.5 rounded-xl bg-primary/10 text-primary border border-primary/20">
          <FolderTree class="h-5 w-5" />
        </div>
        <div>
          <div class="text-[10px] font-black uppercase tracking-wider text-muted-foreground">Total Groups</div>
          <div class="text-lg font-black text-foreground">{{ groups.length }}</div>
        </div>
      </div>

      <div class="p-3.5 rounded-2xl bg-card border border-border flex items-center gap-3">
        <div class="p-2.5 rounded-xl bg-blue-500/10 text-blue-600 dark:text-blue-400 border border-blue-500/20">
          <Building2 class="h-5 w-5" />
        </div>
        <div>
          <div class="text-[10px] font-black uppercase tracking-wider text-muted-foreground">Root Plants</div>
          <div class="text-lg font-black text-foreground">{{ rootGroups.length }}</div>
        </div>
      </div>

      <div class="p-3.5 rounded-2xl bg-card border border-border flex items-center gap-3">
        <div class="p-2.5 rounded-xl bg-teal-500/10 text-teal-600 dark:text-teal-400 border border-teal-500/20">
          <Layers class="h-5 w-5" />
        </div>
        <div>
          <div class="text-[10px] font-black uppercase tracking-wider text-muted-foreground">Sub-Lines & Cells</div>
          <div class="text-lg font-black text-foreground">{{ Math.max(0, groups.length - rootGroups.length) }}</div>
        </div>
      </div>

      <div class="p-3.5 rounded-2xl bg-card border border-border flex items-center gap-3">
        <div class="p-2.5 rounded-xl bg-purple-500/10 text-purple-600 dark:text-purple-400 border border-purple-500/20">
          <Sparkles class="h-5 w-5" />
        </div>
        <div>
          <div class="text-[10px] font-black uppercase tracking-wider text-muted-foreground">Cluster Tags</div>
          <div class="text-lg font-black text-foreground">{{ totalClustersCount }}</div>
        </div>
      </div>
    </div>

    <!-- Main Content Grid -->
    <div class="grid grid-cols-1 lg:grid-cols-12 gap-6 mt-2" :class="isModal ? 'max-h-[70vh] overflow-y-auto pr-1' : ''">
      <!-- Hierarchy Tree View (7 cols on page, 6 on modal) -->
      <div :class="isModal ? 'lg:col-span-6 space-y-3' : 'lg:col-span-7 space-y-3'">
        <div class="flex items-center justify-between pb-2 border-b border-border">
          <h4 class="text-xs font-black uppercase tracking-wider text-muted-foreground flex items-center gap-2">
            <Layers class="w-4 h-4 text-primary" />
            <span>Group Structure Hierarchy</span>
          </h4>
          <div class="flex items-center gap-2">
            <span class="text-[10px] text-muted-foreground font-mono">{{ groups.length }} groups configured</span>
            <Button
              v-if="!isModal"
              size="sm"
              class="h-7 bg-primary hover:bg-primary/90 text-primary-foreground text-xs font-bold gap-1 rounded-lg cursor-pointer"
              @click="startCreate(null)"
            >
              <Plus class="h-3.5 w-3.5" />
              Add Root Group
            </Button>
          </div>
        </div>

        <div v-if="loadError" class="p-3 text-xs text-foreground border border-border rounded-xl bg-muted" role="alert">
          Machine groups could not be loaded: {{ loadError }}
        </div>

        <div v-if="showSkeleton || (isLoading && groups.length === 0)" role="status" aria-busy="true" data-testid="machine-group-tree-skeleton">
          <span class="sr-only">Loading machine group hierarchy...</span>
          <SkeletonCardGrid :count="3" grid-class="grid-cols-1 gap-3" card-class="h-28" />
        </div>

        <div v-else-if="groups.length === 0 && !loadError" class="p-12 text-center text-muted-foreground text-xs border border-dashed border-border rounded-2xl">
          No groups configured yet. Click "Add Root Group" to begin defining factory envelopes.
        </div>

        <ul v-if="rootGroups.length > 0" role="tree" aria-label="Machine group hierarchy" class="space-y-3">
          <MachineGroupTreeNode
            v-for="root in rootGroups"
            :key="root.id"
            :group="root"
            :children-by-parent="childrenByParent"
            :depth="0"
            :selected-id="selectedGroupId"
            class="rounded-2xl border border-border bg-card p-3"
            @add="startCreate"
            @edit="startEdit"
            @delete="requestDelete"
          />
        </ul>
      </div>

      <!-- Create / Edit Form Panel (5 cols on page, 6 on modal) -->
      <div id="group-form-panel" :class="isModal ? 'lg:col-span-6' : 'lg:col-span-5'">
        <div class="rounded-2xl border border-border bg-card p-4 sm:p-5 space-y-4 sticky top-6 shadow-xs">
          <div class="flex items-center justify-between pb-3 border-b border-border">
            <h4 class="text-xs font-black uppercase tracking-wider text-foreground flex items-center gap-2">
              <Cpu class="w-4 h-4 text-primary" />
              <span>{{ isCreating ? 'Create New Envelope Group' : isEditing ? 'Edit Envelope Group' : 'Group Configuration' }}</span>
            </h4>
            <div class="flex items-center gap-1.5">
              <Badge v-if="isCreating || isEditing" variant="outline" class="text-[9px] uppercase font-bold border-primary/40 text-primary bg-primary/10">
                {{ isCreating ? 'New' : 'Editing' }}
              </Badge>
              <button
                v-if="isCreating || isEditing"
                type="button"
                @click="isCreating = false; isEditing = false"
                class="p-1 text-muted-foreground hover:text-foreground rounded-lg cursor-pointer"
                title="Dismiss drawer"
              >
                <X class="h-3.5 w-3.5" />
              </button>
            </div>
          </div>

          <div v-if="!isCreating && !isEditing" class="p-10 text-center text-muted-foreground text-xs space-y-3">
            <FolderTree class="w-8 h-8 text-muted-foreground/60 mx-auto" />
            <p>Select a group from the hierarchy tree to inspect or edit its properties, or start a new group.</p>
            <Button
              size="sm"
              class="bg-primary hover:bg-primary/90 text-primary-foreground font-bold text-xs cursor-pointer"
              @click="startCreate(null)"
            >
              <Plus class="h-3.5 w-3.5 mr-1" />
              Create Root Group
            </Button>
          </div>

          <div v-else class="space-y-4">
            <div class="space-y-1.5">
              <label class="text-[11px] font-bold text-muted-foreground uppercase">Group Name</label>
              <Input
                v-model="form.name"
                placeholder="e.g. Line 06 — Module Assembly (AUDI)"
                class="bg-background border-border text-foreground text-xs rounded-xl focus:border-primary focus:ring-1 focus:ring-primary"
              />
            </div>

            <div class="space-y-1.5">
              <label class="text-[11px] font-bold text-muted-foreground uppercase">Parent Envelope Group</label>
              <select
                v-model="form.parentId"
                class="w-full h-9 rounded-xl bg-background border border-border text-foreground text-xs px-3 focus:outline-hidden focus:border-primary"
              >
                <option :value="null">None (Root Level Plant)</option>
                <option v-for="g in parentOptions" :key="g.id" :value="g.id">
                  {{ g.name }}
                </option>
              </select>
            </div>

            <div class="space-y-1.5">
              <label class="text-[11px] font-bold text-muted-foreground uppercase">Lead Engineer / Dedicated Owner</label>
              <Input
                v-model="form.leadEngineerName"
                placeholder="e.g. Engineer Orwell"
                class="bg-background border-border text-foreground text-xs rounded-xl focus:border-primary focus:ring-1 focus:ring-primary"
              />
            </div>

            <div class="space-y-1.5">
              <label class="text-[11px] font-bold text-muted-foreground uppercase">Description</label>
              <textarea
                v-model="form.description"
                placeholder="Operational purpose, line capacity, or special tooling notes..."
                class="w-full rounded-xl bg-background border border-border text-foreground text-xs p-3 min-h-[70px] focus:outline-hidden focus:border-primary"
              ></textarea>
            </div>

            <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <div class="space-y-1.5">
                <label for="mg-group-type" class="text-[11px] font-bold text-muted-foreground uppercase">Group Type</label>
                <select
                  id="mg-group-type"
                  v-model="form.groupType"
                  class="w-full h-9 rounded-xl bg-background border border-border text-foreground text-xs px-3 focus:outline-hidden focus:border-primary"
                >
                  <option value="">Not set</option>
                  <option v-for="t in MACHINE_GROUP_TYPES" :key="t" :value="t">{{ t }}</option>
                </select>
              </div>

              <div class="space-y-1.5">
                <label for="mg-owner" class="text-[11px] font-bold text-muted-foreground uppercase">Owning Organisation</label>
                <select
                  v-if="canChooseOrganization"
                  id="mg-owner"
                  v-model="form.organizationId"
                  class="w-full h-9 rounded-xl bg-background border border-border text-foreground text-xs px-3 focus:outline-hidden focus:border-primary"
                >
                  <option :value="null">Platform-managed (no organisation)</option>
                  <option v-for="o in organizations" :key="o.id" :value="o.id">{{ o.name }}</option>
                </select>
                <p v-else id="mg-owner" class="h-9 flex items-center text-xs text-foreground px-3 rounded-xl border border-border bg-muted/40" :title="isCreating ? 'New groups belong to your active organisation' : undefined">
                  {{ isCreating ? 'Your active organisation' : organizationName(form.organizationId) }}
                </p>
              </div>
            </div>

            <!-- Members: machines of the fleet -->
            <fieldset class="space-y-1.5">
              <legend class="text-[11px] font-bold text-muted-foreground uppercase flex items-center justify-between w-full">
                <span>Member Machines</span>
                <span class="text-[10px] text-primary font-mono">{{ form.machineIds.length }} selected</span>
              </legend>
              <Input
                v-model="memberSearch"
                placeholder="Filter machines by name, identifier or type"
                aria-label="Filter machines"
                class="bg-background border-border text-foreground text-xs rounded-xl h-8"
              />
              <div class="p-2 rounded-xl bg-muted/30 border border-border max-h-48 overflow-y-auto space-y-0.5">
                <p v-if="machines.length === 0" class="text-[11px] text-muted-foreground p-1">No machines visible to you.</p>
                <label
                  v-for="m in filteredMachines"
                  :key="m.id"
                  class="flex items-center gap-2 p-1 rounded-lg text-[11px] cursor-pointer hover:bg-muted/80"
                >
                  <input
                    type="checkbox"
                    class="accent-primary"
                    :checked="form.machineIds.includes(m.id)"
                    @change="toggleIn(form.machineIds, m.id)"
                  />
                  <span class="truncate text-foreground">{{ machineLabel(m) }}</span>
                  <span v-if="m.machineType" class="ml-auto text-[10px] font-mono text-muted-foreground truncate">{{ m.machineType }}</span>
                </label>
              </div>
            </fieldset>

            <!-- Machine types of the fleet -->
            <fieldset class="space-y-1.5">
              <legend class="text-[11px] font-bold text-muted-foreground uppercase flex items-center justify-between w-full">
                <span>Dedicated Machine Types</span>
                <span class="text-[10px] text-primary font-mono">{{ form.machineTypes.length }} selected</span>
              </legend>
              <p v-if="availableMachineTypes.length === 0" class="text-[11px] text-muted-foreground">No machine types in the fleet yet.</p>
              <div v-else class="grid grid-cols-2 gap-1.5 p-2 rounded-xl bg-muted/30 border border-border max-h-48 overflow-y-auto">
                <button
                  v-for="mt in availableMachineTypes"
                  :key="mt"
                  type="button"
                  :aria-pressed="form.machineTypes.includes(mt)"
                  class="flex items-center gap-2 p-1.5 rounded-lg text-left transition-colors text-[11px] cursor-pointer"
                  :class="form.machineTypes.includes(mt) ? 'bg-primary/10 text-primary border border-primary/30 font-bold' : 'text-muted-foreground hover:bg-muted/80'"
                  @click="toggleIn(form.machineTypes, mt)"
                >
                  <div
                    class="w-3.5 h-3.5 rounded border flex items-center justify-center shrink-0"
                    :class="form.machineTypes.includes(mt) ? 'bg-primary border-primary text-primary-foreground' : 'border-muted-foreground/40 bg-background'"
                  >
                    <Check v-if="form.machineTypes.includes(mt)" class="w-2.5 h-2.5 text-primary-foreground" />
                  </div>
                  <span class="truncate">{{ mt }}</span>
                </button>
              </div>
            </fieldset>

            <!-- Form Actions -->
            <div class="flex items-center justify-end gap-2 pt-3 border-t border-border">
              <Button
                variant="outline"
                size="sm"
                class="border-border text-muted-foreground hover:text-foreground hover:bg-accent rounded-xl cursor-pointer"
                @click="isCreating = false; isEditing = false"
              >
                Cancel
              </Button>
              <Button
                size="sm"
                class="bg-primary hover:bg-primary/90 text-primary-foreground font-bold rounded-xl cursor-pointer"
                :disabled="isSaving || !form.name.trim()"
                @click="saveGroup"
              >
                {{ isCreating ? 'Create Group' : 'Save Changes' }}
              </Button>
            </div>
          </div>
        </div>
      </div>
    </div>

    <ConfirmActionDialog
      :open="pendingDelete !== null"
      :title="`Delete machine group '${pendingDelete?.name ?? ''}'?`"
      :description="pendingDeleteChildren > 0
        ? `Its ${pendingDeleteChildren} sub-group(s) move up one level. Member machines are not deleted.`
        : 'Member machines are not deleted.'"
      confirm-label="Delete group"
      :busy="isDeleting"
      @update:open="(v) => { if (!v) pendingDelete = null }"
      @confirm="confirmDelete"
    />
  </div>
</template>
