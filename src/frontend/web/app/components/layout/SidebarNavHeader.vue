<script setup lang="ts">
/**
 * The sidebar's organisation switcher (UI review r10: it was the shadcn sample "Heimdall ⌘1 / Add team", so a user
 * in two organisations could not switch). It lists the organisations the user is a member of (Better-Auth
 * `organization.list`, the only ones `setActive` accepts), marks the active one and switches with
 * `switchOrganization`; the page then reloads so every list reads the new organisation's data. A user without an
 * organisation is told so and what to do; "All organisations" leads to the directory page.
 */
import { computed, onMounted, ref } from 'vue'
import { toast } from 'vue-sonner'
import { useSidebar } from '~/components/ui/sidebar'
import { useAuthSession } from '~/composables/useAuthSession'
import { authClient } from '~/utils/auth-client'
import { fetchErrorMessage } from '~/utils/fetchError'
import { NO_MEMBERSHIP_MESSAGE } from '~/utils/firstRun'

interface Membership { id: string; name: string }

const { isMobile } = useSidebar()
const { activeOrg, switchOrganization, isSwitchingOrg } = useAuthSession()

const memberships = ref<Membership[]>([])
const loaded = ref(false)
const loadFailed = ref(false)

async function loadMemberships() {
  try {
    const res = await authClient.organization.list()
    const list = Array.isArray(res?.data) ? res.data : []
    memberships.value = list
      .filter((o: any) => typeof o?.id === 'string' && o.id)
      .map((o: any) => ({ id: o.id as string, name: typeof o.name === 'string' && o.name.trim() ? o.name.trim() : o.id as string }))
      .sort((a, b) => a.name.localeCompare(b.name))
    loadFailed.value = !!res?.error
  } catch {
    loadFailed.value = true
  } finally {
    loaded.value = true
  }
}
onMounted(() => { void loadMemberships() })

const activeId = computed(() => (activeOrg.value as { id?: string } | null)?.id ?? null)
const activeName = computed(() => (activeOrg.value as { name?: string } | null)?.name
  ?? (loaded.value && memberships.value.length === 0 ? 'No organisation' : 'No active organisation'))

async function pick(org: Membership) {
  if (org.id === activeId.value || isSwitchingOrg.value) return
  try {
    await switchOrganization(org.id)
    toast.success(`Switched to ${org.name}.`)
    // Every page reads the active organisation when it loads: reload so no list keeps the old organisation's rows.
    if (typeof window !== 'undefined') window.location.reload()
  } catch (err) {
    toast.error(fetchErrorMessage(err, `Could not switch to ${org.name}.`))
  }
}
</script>

<template>
  <SidebarMenu>
    <SidebarMenuItem>
      <DropdownMenu>
        <DropdownMenuTrigger as-child>
          <SidebarMenuButton
            size="lg"
            class="data-[state=open]:bg-sidebar-accent data-[state=open]:text-sidebar-accent-foreground"
            data-testid="org-switcher"
            :aria-label="`Organisation: ${activeName}. Switch organisation`"
          >
            <div class="aspect-square size-8 flex items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground">
              <Icon name="i-lucide-shield" class="size-4" />
            </div>
            <div class="grid flex-1 text-left text-sm leading-tight">
              <span class="truncate font-semibold">Heimdall</span>
              <span class="truncate text-xs" data-testid="org-switcher-active">{{ activeName }}</span>
            </div>
            <Icon name="i-lucide-chevrons-up-down" class="ml-auto" />
          </SidebarMenuButton>
        </DropdownMenuTrigger>
        <DropdownMenuContent
          class="min-w-56 w-[--radix-dropdown-menu-trigger-width] rounded-lg"
          align="start"
          :side="isMobile ? 'bottom' : 'right'"
        >
          <DropdownMenuLabel class="text-xs text-muted-foreground">
            Your organisations
          </DropdownMenuLabel>
          <DropdownMenuItem v-if="!loaded" disabled class="p-2 text-xs">Loading…</DropdownMenuItem>
          <DropdownMenuItem v-else-if="loadFailed && memberships.length === 0" disabled class="p-2 text-xs" data-testid="org-switcher-error">
            Your organisations could not be loaded.
          </DropdownMenuItem>
          <DropdownMenuItem v-else-if="memberships.length === 0" disabled class="p-2 text-xs whitespace-normal" data-testid="org-switcher-none">
            {{ NO_MEMBERSHIP_MESSAGE }}
          </DropdownMenuItem>
          <DropdownMenuItem
            v-for="org in memberships"
            :key="org.id"
            class="gap-2 p-2"
            :data-testid="`org-switcher-item-${org.id}`"
            :aria-current="org.id === activeId ? 'true' : undefined"
            @select="pick(org)"
          >
            <div class="size-6 flex items-center justify-center border rounded-sm shrink-0">
              <Icon :name="org.id === activeId ? 'i-lucide-check' : 'i-lucide-building-2'" class="size-4" />
            </div>
            <span class="truncate">{{ org.name }}</span>
          </DropdownMenuItem>
          <DropdownMenuSeparator />
          <DropdownMenuItem as-child class="gap-2 p-2">
            <NuxtLink to="/dashboard/organizations" data-testid="org-switcher-directory">
              <div class="size-6 flex items-center justify-center border rounded-md bg-background">
                <Icon name="i-lucide-building" class="size-4" />
              </div>
              <span class="text-muted-foreground font-medium">All organisations</span>
            </NuxtLink>
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    </SidebarMenuItem>
  </SidebarMenu>
</template>
