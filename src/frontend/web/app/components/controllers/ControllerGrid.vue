<script setup lang="ts">
import type { IndustrialController } from '~/types/domain'
import { Monitor } from 'lucide-vue-next'
import ControllerCard from '~/components/controllers/ControllerCard.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { useGlobalContextMenu } from '~/composables/useGlobalContextMenu'
import { useAppI18n } from '~/composables/useAppI18n'

defineProps<{
  controllers: IndustrialController[]
  loading?: boolean
  selectedId?: string
}>()

const emit = defineEmits<{
  (e: 'select', controller: IndustrialController): void
  (e: 'queue-command', controller: IndustrialController): void
  (e: 'link-dxf', controller: IndustrialController): void
  (e: 'locate-dxf', handle: string): void
  (e: 'quick-view', controller: IndustrialController): void
}>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const { canManageEndpoints, canExecuteRemote } = useRbacPermission()
const { openContextMenu } = useGlobalContextMenu()

const handleCardContextMenu = (pc: IndustrialController, e: MouseEvent) => {
  openContextMenu(e, {
    entityType: 'controller',
    entityId: pc.id,
    entityName: pc.hostname || pc.name,
    handle: pc.pinnedObjectHandle || undefined,
    controllerId: pc.id,
    controllerHostname: pc.hostname,
    machineId: pc.controlledMachines?.[0]?.id,
    machineName: pc.controlledMachines?.[0]?.name,
    ownerTeam: pc.responsibleTeams?.[0] ? { name: pc.responsibleTeams[0].name } : undefined,
    ownerPerson: (pc as any).preferredTechnicianName ? { name: (pc as any).preferredTechnicianName } : undefined
  })
}
</script>

<template>
  <div class="space-y-4">
    <SkeletonCardGrid v-if="loading && controllers.length === 0" :count="6" grid-class="grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-6" card-class="h-60" />

    <div v-else-if="controllers.length === 0" class="p-16 text-center bg-card border border-border rounded-lg text-muted-foreground">
      <Monitor class="w-12 h-12 mx-auto mb-3 opacity-30" />
      <p class="text-xs font-medium text-muted-foreground">{{ t('clients.grid.empty') }}</p>
    </div>

    <div v-else class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-6">
      <ControllerCard
        v-for="pc in controllers"
        :key="pc.id"
        :pc="pc"
        :selected="selectedId === pc.id"
        :can-manage-endpoints="canManageEndpoints"
        :can-execute-remote="canExecuteRemote"
        @select="emit('select', $event)"
        @queue-command="emit('queue-command', $event)"
        @link-dxf="emit('link-dxf', $event)"
        @locate-dxf="emit('locate-dxf', $event)"
        @quick-view="emit('quick-view', $event)"
        @context-menu="handleCardContextMenu"
      />
    </div>
  </div>
</template>
