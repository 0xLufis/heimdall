<script setup lang="ts">
import { ref, computed, watch } from 'vue'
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
import { Label } from '~/components/ui/label'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { MonitorIcon, CpuIcon, ZapIcon, CheckIcon, MapPin, Trash2, X } from 'lucide-vue-next'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{
  open: boolean
  handle?: string
  objectName?: string
  machines: any[]
  clients: any[]
  initialType?: 'machine' | 'client'
  initialId?: string
  initialAssociations?: string[]
}>()

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void
  (e: 'pin', targetType: 'machine' | 'client' | 'lateral', targetId: string, associatedIds: string[], handle?: string): void
  (e: 'unpin', targetType: 'machine' | 'client', targetId: string): void
}>()

const targetType = ref<'machine' | 'client' | 'lateral'>('client')
const targetId = ref('')
const currentHandle = ref('')
const currentObjectName = ref('')
const associatedIds = ref<string[]>([])

const isSaving = ref(false)

// Reset state when opening
watch(() => props.open, (newVal) => {
  if (newVal) {
    targetType.value = props.initialType || 'client'
    targetId.value = props.initialId || ''
    currentHandle.value = props.handle || ''
    currentObjectName.value = props.objectName || ''
    associatedIds.value = props.initialAssociations ? [...props.initialAssociations] : []

    // If an initialId was passed for client, pre-fill its current handle and associations if not already set
    if (props.initialId) {
      if (targetType.value === 'client') {
        const pc = props.clients.find(c => c.id === props.initialId)
        if (pc) {
          if (!currentHandle.value && pc.pinnedObjectHandle) {
            currentHandle.value = pc.pinnedObjectHandle
          }
          if (associatedIds.value.length === 0 && pc.controlledMachines) {
            associatedIds.value = pc.controlledMachines.map((m: any) => m.id)
          }
        }
      } else if (targetType.value === 'machine') {
        const m = props.machines.find(mach => mach.id === props.initialId)
        if (m) {
          if (!currentHandle.value && m.pinnedObjectHandle) {
            currentHandle.value = m.pinnedObjectHandle
          }
          if (associatedIds.value.length === 0 && m.controllers) {
            associatedIds.value = m.controllers.map((c: any) => c.id || c.controllerId)
          }
        }
      }
    }
  }
})

// When targetId changes, if no handle is explicitly provided, fill from target's existing handle
watch(() => targetId.value, (newId) => {
  if (!newId || props.handle) return
  if (targetType.value === 'client') {
    const pc = props.clients.find(c => c.id === newId)
    if (pc?.pinnedObjectHandle && !currentHandle.value) {
      currentHandle.value = pc.pinnedObjectHandle
    }
  } else if (targetType.value === 'machine') {
    const m = props.machines.find(mach => mach.id === newId)
    if (m?.pinnedObjectHandle && !currentHandle.value) {
      currentHandle.value = m.pinnedObjectHandle
    }
  }
})

const handleSave = async () => {
  if (!targetId.value && targetType.value !== 'lateral') return
  isSaving.value = true
  try {
    await emit('pin', targetType.value, targetId.value, associatedIds.value, currentHandle.value)
    emit('update:open', false)
  } finally {
    isSaving.value = false
  }
}

const handleUnpin = async () => {
  if (!targetId.value || targetType.value === 'lateral') return
  isSaving.value = true
  try {
    await emit('unpin', targetType.value, targetId.value)
    emit('update:open', false)
  } finally {
    isSaving.value = false
  }
}

const toggleAssociation = (id: string) => {
  const index = associatedIds.value.indexOf(id)
  if (index === -1) {
    associatedIds.value.push(id)
  } else {
    associatedIds.value.splice(index, 1)
  }
}

// Check if currently selected asset has an existing pin
const isCurrentlyPinned = computed(() => {
  if (!targetId.value) return false
  if (targetType.value === 'client') {
    const pc = props.clients.find(c => c.id === targetId.value)
    return Boolean(pc?.pinnedObjectHandle)
  } else if (targetType.value === 'machine') {
    const m = props.machines.find(mach => mach.id === targetId.value)
    return Boolean(m?.pinnedObjectHandle)
  }
  return false
})

// Find existing pins for lateral link sources
const pinnedObjects = computed(() => {
  const list: any[] = []
  props.clients.forEach((c) => {
    if (c.pinnedObjectHandle) list.push({ id: c.id, name: c.hostname || c.name, handle: c.pinnedObjectHandle, type: 'client' })
  })
  props.machines.forEach((m) => {
    if (m.pinnedObjectHandle) list.push({ id: m.id, name: m.customIdentifier || m.name, handle: m.pinnedObjectHandle, type: 'machine' })
  })
  return list
})
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent :show-close="false" class="sm:max-w-[540px] border-border bg-card text-foreground p-0 overflow-hidden rounded-lg shadow-2xl">
      <DialogHeader class="bg-indigo-950/20 dark:bg-indigo-950/70 p-7 border-b border-border flex flex-row items-center justify-between">
        <div>
          <DialogTitle class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-2.5">
            <MapPin class="h-5 w-5 shrink-0 text-muted-foreground" />
            <span>{{ t('map.pinning.title') }}</span>
          </DialogTitle>
          <DialogDescription class="text-indigo-600 dark:text-indigo-400 text-xs font-bold mt-1.5 opacity-90">
            {{ t('map.pinning.description') }}
          </DialogDescription>
        </div>
        <button
          type="button"
          @click="emit('update:open', false)"
          class="p-2 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
          :title="t('map.pinning.close')"
          :aria-label="t('map.pinning.close')"
        >
          <X class="w-5 h-5" />
        </button>
      </DialogHeader>

      <div class="grid gap-6 p-7 overflow-y-auto max-h-[62vh] custom-scrollbar">

        <!-- Mapping Target Category -->
        <div class="space-y-3">
          <Label class="text-xs font-medium text-muted-foreground ml-1">{{ t('map.pinning.mode') }}</Label>
          <div class="flex p-1 bg-muted/60 rounded-lg border border-border gap-1">
            <Button
              type="button"
              variant="ghost"
              @click="targetType = 'client'"
              :class="targetType === 'client' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
              class="flex-1 flex items-center justify-center gap-2 py-3 rounded-lg text-2xs font-semibold transition-colors h-auto border-0"
            >
              <MonitorIcon class="h-3.5 w-3.5" />
              {{ t('map.pinning.controllerPc') }}
            </Button>
            <Button
              type="button"
              variant="ghost"
              @click="targetType = 'machine'"
              :class="targetType === 'machine' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
              class="flex-1 flex items-center justify-center gap-2 py-3 rounded-lg text-2xs font-semibold transition-colors h-auto border-0"
            >
              <CpuIcon class="h-3.5 w-3.5" />
              {{ t('map.pinning.stationMachine') }}
            </Button>
            <Button
              type="button"
              variant="ghost"
              @click="targetType = 'lateral'"
              :class="targetType === 'lateral' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
              class="flex-1 flex items-center justify-center gap-2 py-3 rounded-lg text-2xs font-semibold transition-colors h-auto border-0"
            >
              <ZapIcon class="h-3.5 w-3.5" />
              {{ t('map.pinning.lateral') }}
            </Button>
          </div>
        </div>

        <!-- DXF Handle Tag Input / Indicator -->
        <div class="space-y-2">
          <div class="flex items-center justify-between">
            <Label class="text-xs font-medium text-muted-foreground ml-1">{{ t('map.pinning.handle') }}</Label>
            <span v-if="currentObjectName" class="text-2xs font-mono text-indigo-600 dark:text-indigo-400 truncate max-w-[200px]">
              {{ t('map.pinning.block', { name: currentObjectName }) }}
            </span>
          </div>
          <div class="relative">
            <Input
              v-model="currentHandle"
              :placeholder="t('map.pinning.handlePlaceholder')"
              class="w-full h-12 bg-background border-border rounded-lg font-mono font-bold text-xs text-foreground pl-10 focus:border-indigo-500 focus:ring-1 focus:ring-indigo-500"
            />
            <MapPin class="size-4 text-indigo-600 dark:text-indigo-400 absolute left-3.5 top-1/2 -translate-y-1/2" />
          </div>
          <p class="text-2xs text-muted-foreground ml-1">{{ t('map.pinning.handleHint') }}</p>
        </div>

        <!-- Machine/Client Selection -->
        <div v-if="targetType !== 'lateral'" class="space-y-6">
          <div class="space-y-2">
            <Label class="text-xs font-medium text-muted-foreground ml-1">
              {{ targetType === 'client' ? t('map.pinning.selectController') : t('map.pinning.selectStation') }}
            </Label>
            <SearchableSelect
              v-model="targetId"
              :options="targetType === 'client'
                ? clients.map(c => ({ id: c.id, label: c.hostname || c.name, sublabel: [c.ipAddress, c.pinnedObjectHandle ? t('map.pinning.pinned', { handle: c.pinnedObjectHandle }) : ''].filter(Boolean).join(' · ') || undefined }))
                : machines.map(m => ({ id: m.id, label: m.customIdentifier || m.name, sublabel: m.pinnedObjectHandle ? t('map.pinning.pinned', { handle: m.pinnedObjectHandle }) : undefined }))"
              :placeholder="t('map.pinning.selectTarget')"
              :aria-label="targetType === 'client' ? t('map.pinning.controllerPc') : t('map.pinning.productionStation')"
            />
          </div>

          <!-- Multiple Associations -->
          <div v-if="targetId" class="space-y-3 animate-in fade-in slide-in-from-top-2 duration-300">
            <div class="flex items-center justify-between">
              <Label class="text-xs font-medium text-muted-foreground ml-1">
                {{ targetType === 'client' ? t('map.pinning.associateStations') : t('map.pinning.associateControllers') }}
              </Label>
              <span class="text-2xs text-muted-foreground font-mono">{{ t('map.pinning.selected', { count: associatedIds.length }) }}</span>
            </div>

            <div class="grid grid-cols-1 gap-2 max-h-44 overflow-y-auto pr-2 custom-scrollbar bg-muted/30 p-2 rounded-lg border border-border">
              <template v-if="targetType === 'client'">
                <div
                  v-for="m in machines"
                  :key="m.id"
                  @click="toggleAssociation(m.id)"
                  class="flex items-center justify-between p-2.5 bg-card rounded-lg border border-border hover:border-indigo-500/40 transition-colors cursor-pointer group/item"
                >
                  <div class="flex items-center gap-2.5 truncate">
                    <div
                      class="h-4 w-4 rounded-md border flex items-center justify-center shrink-0 transition-colors"
                      :class="associatedIds.includes(m.id) ? 'bg-indigo-600 border-indigo-600' : 'border-border bg-background group-hover/item:border-muted-foreground'"
                    >
                      <CheckIcon v-if="associatedIds.includes(m.id)" class="h-3 w-3 text-white" />
                    </div>
                    <span class="text-xs font-bold text-foreground truncate">{{ m.customIdentifier || m.name }}</span>
                  </div>
                  <span v-if="m.pinnedObjectHandle" class="text-2xs font-mono text-muted-foreground bg-muted px-2 py-0.5 rounded-full border border-border shrink-0">
                    {{ m.pinnedObjectHandle }}
                  </span>
                </div>
              </template>
              <template v-else>
                <div
                  v-for="c in clients"
                  :key="c.id"
                  @click="toggleAssociation(c.id)"
                  class="flex items-center justify-between p-2.5 bg-card rounded-lg border border-border hover:border-indigo-500/40 transition-colors cursor-pointer group/item"
                >
                  <div class="flex items-center gap-2.5 truncate">
                    <div
                      class="h-4 w-4 rounded-md border flex items-center justify-center shrink-0 transition-colors"
                      :class="associatedIds.includes(c.id) ? 'bg-indigo-600 border-indigo-600' : 'border-border bg-background group-hover/item:border-muted-foreground'"
                    >
                      <CheckIcon v-if="associatedIds.includes(c.id)" class="h-3 w-3 text-white" />
                    </div>
                    <div class="flex flex-col truncate">
                      <span class="text-xs font-bold text-foreground truncate">{{ c.hostname || c.name }}</span>
                      <span class="text-2xs text-muted-foreground font-mono">{{ c.macAddress || c.ipAddress }}</span>
                    </div>
                  </div>
                  <span v-if="c.pinnedObjectHandle" class="text-2xs font-mono text-muted-foreground bg-muted px-2 py-0.5 rounded-full border border-border shrink-0">
                    {{ c.pinnedObjectHandle }}
                  </span>
                </div>
              </template>
            </div>
          </div>
        </div>

        <!-- Lateral Link Mode -->
        <div v-else class="space-y-5 animate-in fade-in duration-300">
          <div class="p-4 bg-indigo-500/10 dark:bg-indigo-950/30 border border-indigo-500/20 dark:border-indigo-900/50 rounded-lg text-2xs text-indigo-700 dark:text-indigo-300 font-bold leading-relaxed">
            {{ t('map.pinning.lateralBefore') }} <span class="font-mono text-foreground font-semibold">{{ currentHandle || t('map.pinning.notAvailable') }}</span> {{ t('map.pinning.lateralAfter') }}
          </div>

          <div class="space-y-2">
            <Label class="text-xs font-medium text-muted-foreground ml-1">{{ t('map.pinning.peerTarget') }}</Label>
            <SearchableSelect
              v-model="targetId"
              :options="pinnedObjects.filter(o => o.handle !== currentHandle).map(obj => ({ id: obj.id, label: obj.name, sublabel: `${obj.type === 'client' ? t('map.pinning.typeClient') : t('map.pinning.typeMachine')} · ${obj.handle}` }))"
              :placeholder="t('map.pinning.selectPeer')"
              :aria-label="t('map.pinning.peerTargetLabel')"
            />
          </div>
        </div>
      </div>

      <DialogFooter class="p-7 pt-2 flex flex-col sm:flex-row items-center gap-3 border-t border-border bg-muted/20">
        <Button
          v-if="isCurrentlyPinned && targetType !== 'lateral'"
          type="button"
          variant="outline"
          @click="handleUnpin"
          :disabled="isSaving"
          class="w-full sm:w-auto rounded-lg h-11 text-2xs font-semibold text-rose-600 dark:text-rose-400 border-rose-500/30 dark:border-rose-900/40 bg-rose-500/10 dark:bg-rose-950/20 hover:bg-rose-500/20 dark:hover:bg-rose-950/50 flex items-center gap-1.5 px-4"
        >
          <Trash2 class="size-3.5" />
          <span>{{ t('map.pinning.unpin') }}</span>
        </Button>

        <div class="flex-1 hidden sm:block"></div>

        <div class="flex items-center gap-2.5 w-full sm:w-auto justify-end">
          <Button
            type="button"
            variant="ghost"
            @click="emit('update:open', false)"
            class="rounded-lg h-11 text-2xs font-semibold text-muted-foreground hover:bg-muted hover:text-foreground transition-colors px-4"
          >
            {{ t('map.pinning.cancel') }}
          </Button>
          <Button
            type="button"
            @click="handleSave"
            :disabled="(!targetId && targetType !== 'lateral') || isSaving || !currentHandle"
            class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg h-11 transition-colors font-semibold text-2xs px-6 flex items-center gap-2"
          >
            <CheckIcon class="size-3.5" />
            <span>{{ isSaving ? t('map.pinning.committing') : t('map.pinning.apply') }}</span>
          </Button>
        </div>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>

<style scoped>
.custom-scrollbar::-webkit-scrollbar {
  width: 5px;
}
.custom-scrollbar::-webkit-scrollbar-track {
  background: rgba(100, 116, 139, 0.1);
  border-radius: 9999px;
}
.custom-scrollbar::-webkit-scrollbar-thumb {
  background: rgba(130, 143, 159, 0.4);
  border-radius: 9999px;
}
</style>
