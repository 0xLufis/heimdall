<script setup lang="ts">
/**
 * The station's 3D model with the installed parts bound to its CAD slots, plus (for endpoint
 * managers) the model link and component telemetry binding editors. On a shared station (no organisation) the
 * editors are left out for viewers without plant-wide access, with the reason (`rowChangeRefusal`): the backend
 * answers 403 to a tenant's model or telemetry-binding change there. Shared by the station page
 * ("3D & schematic" tab) and the station quick view.
 *
 * Props: machine, tree (`useStationTopology`), height (CSS height of the viewport).
 * Emits `model-saved` (new model URL or null) after the model link changed.
 */
import { computed, ref, watch } from 'vue'
import { Box } from 'lucide-vue-next'
import Machine3dDigitalTwin from '~/components/cad/Machine3dDigitalTwin.vue'
import StationModelLinkEditor from '~/components/cad/StationModelLinkEditor.vue'
import ComponentTelemetryBindingEditor from '~/components/cad/ComponentTelemetryBindingEditor.vue'
import PageSection from '~/components/common/PageSection.vue'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import type { StationTree } from '~/composables/useStationTopology'
import { useAppI18n } from '~/composables/useAppI18n'

const props = withDefaults(defineProps<{
  machine?: any | null
  tree: StationTree | null
  height?: string
}>(), { machine: null, height: '560px' })

defineEmits<{ 'model-saved': [url: string | null] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const { canManageEndpoints } = useRbacPermission()
const { refusal } = useRowWriteAccess()
const readOnlyReason = computed(() => (props.machine ? refusal(props.machine, 'station') : null))
const canEdit = computed(() => !!canManageEndpoints.value && !!props.machine?.id && !readOnlyReason.value)
const selectedSlot = ref<string | null>(null)
// Only real installed parts bind to CAD meshes; an empty list leaves meshes unbound rather than
// presenting a fabricated bill of materials.
const parts = computed<any[]>(() => props.tree?.installedParts ?? [])
const slotOf = (part: any) => part.cad3dNodePath || part.functionalSlotIdentifier || null
const boundParts = computed(() => parts.value.filter(slotOf))

watch(() => props.tree?.stationId, () => { selectedSlot.value = null })
</script>

<template>
  <div class="grid grid-cols-1 xl:grid-cols-[minmax(0,1fr)_18rem] gap-4" data-testid="station-twin">
    <div class="min-w-0 space-y-3">
      <ClientOnly>
        <Machine3dDigitalTwin
          :key="`${tree?.stationId || machine?.id || 'station'}|${tree?.model3dUrl || ''}`"
          :model-url="tree?.model3dUrl || null"
          :selected-slot="selectedSlot"
          :station-id="machine?.id || machine?.customIdentifier || null"
          :components="parts"
          :height="height"
          @select-slot="selectedSlot = $event"
        />
        <template #fallback>
          <div class="w-full rounded-lg border border-border bg-muted/30 flex flex-col items-center justify-center p-6 text-center" :style="{ height }">
            <Box class="size-6 text-muted-foreground mb-2" aria-hidden="true" />
            <span class="text-sm text-muted-foreground">{{ t('machines.twin.loading') }}</span>
          </div>
        </template>
      </ClientOnly>
      <ReadOnlyNotice v-if="canManageEndpoints && readOnlyReason" :message="readOnlyReason" />
      <StationModelLinkEditor
        v-if="canEdit"
        :station-id="machine.id"
        :model-url="tree?.model3dUrl || null"
        @saved="$emit('model-saved', $event)"
      />
      <ComponentTelemetryBindingEditor v-if="canEdit" :station-id="machine.id" />
    </div>

    <PageSection :title="t('machines.twin.slotsTitle')" :count="boundParts.length" :description="t('machines.twin.slotsDescription')" flush>
      <p v-if="boundParts.length === 0" class="px-4 py-6 text-sm text-muted-foreground text-center">{{ t('machines.twin.noSlots') }}</p>
      <ul v-else class="max-h-[28rem] overflow-y-auto divide-y divide-border">
        <li v-for="part in boundParts" :key="part.id || slotOf(part)">
          <button
            type="button"
            class="w-full text-left px-3 py-2 cursor-pointer transition-colors focus-visible:outline-2 focus-visible:outline-ring focus-visible:-outline-offset-2"
            :class="selectedSlot === slotOf(part) ? 'bg-primary/10' : 'hover:bg-muted/50'"
            :aria-pressed="selectedSlot === slotOf(part)"
            @click="selectedSlot = slotOf(part)"
          >
            <span class="block text-[13px] text-foreground truncate">{{ part.displayName || part.name || slotOf(part) }}</span>
            <span class="block text-xs text-muted-foreground font-mono truncate">{{ slotOf(part) }}<template v-if="part.technology"> · <span class="font-sans">{{ part.technology }}</span></template></span>
          </button>
        </li>
      </ul>
    </PageSection>
  </div>
</template>
