<script setup lang="ts">
/**
 * "Switch Persona" submenu of the sidebar user menu: a dev / debug feature, compiled only into dev builds
 * (`__HEIMDALL_DEV__`; SidebarNavFooter loads it lazily and a production build drops it).
 */
import { useAuthSession } from '~/composables/useAuthSession'
import RoleBadge from '~/components/dashboard/RoleBadge.vue'

const { simulatedPersona, setSimulatedPersona, clearSimulatedPersona, DEMO_PERSONAS } = useAuthSession()
</script>

<template>
  <DropdownMenuSub>
    <DropdownMenuSubTrigger class="flex items-center gap-2 cursor-pointer">
      <Icon name="i-lucide-user-check" class="h-4 w-4 text-cyan-400" />
      <span>Switch Persona</span>
    </DropdownMenuSubTrigger>
    <DropdownMenuSubContent class="w-72 max-h-80 overflow-y-auto p-1">
      <div class="px-2 py-1 text-[10px] uppercase font-bold text-muted-foreground tracking-wider">
        Simulate Role Privileges
      </div>
      <DropdownMenuItem 
        v-for="p in DEMO_PERSONAS" 
        :key="p.id" 
        @click="setSimulatedPersona(p)"
        class="flex items-center justify-between gap-2 text-xs py-1.5 cursor-pointer"
        :class="{ 'bg-primary/10 font-bold': simulatedPersona?.id === p.id }"
      >
        <span class="truncate">{{ p.name }}</span>
        <RoleBadge :role="p.role" class="scale-75 origin-right shrink-0" />
      </DropdownMenuItem>
      <DropdownMenuSeparator />
      <DropdownMenuItem 
        @click="clearSimulatedPersona"
        class="flex items-center gap-2 text-xs text-muted-foreground cursor-pointer"
        :disabled="!simulatedPersona"
      >
        <Icon name="i-lucide-rotate-ccw" class="h-3.5 w-3.5" />
        <span>Reset to Real User</span>
      </DropdownMenuItem>
    </DropdownMenuSubContent>
  </DropdownMenuSub>
</template>
