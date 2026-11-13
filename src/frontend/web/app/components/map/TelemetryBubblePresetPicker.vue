<script setup lang="ts">
/**
 * Picks which readings the plant map's telemetry bubbles show: built-in presets, the user's own
 * saved presets (stored per user by the BFF) and per-reading toggles.
 */
import { onMounted, ref, watch } from 'vue'
import { SlidersHorizontal, Trash2 } from 'lucide-vue-next'
import { Popover, PopoverTrigger, PopoverContent } from '@/components/ui/popover'
import { useTelemetryBubblePresets } from '~/composables/useTelemetryBubblePresets'
import { BUBBLE_FIELD_KEYS, BUBBLE_FIELD_LABELS, MAX_PRESET_NAME_LENGTH, type BubbleFields } from '~/utils/telemetryBubblePresets'

const props = defineProps<{ fields: BubbleFields }>()
const emit = defineEmits<{ (e: 'update:fields', fields: BubbleFields): void }>()

const { fields, presets, activePresetId, canSaveMore, error, saving, load, applyPreset, toggleField, saveCurrentAs, deletePreset } =
  useTelemetryBubblePresets(props.fields)
const newName = ref('')

watch(fields, f => emit('update:fields', { ...f }), { deep: true })
watch(() => props.fields, (f) => {
  if (BUBBLE_FIELD_KEYS.some(k => f[k] !== fields.value[k])) fields.value = { ...f }
}, { deep: true })
onMounted(load)

async function save() {
  if (await saveCurrentAs(newName.value)) newName.value = ''
}
</script>

<template>
  <Popover>
    <PopoverTrigger as-child>
      <button
        type="button"
        class="px-2 py-1 rounded-lg text-[11px] font-medium transition-colors flex items-center gap-1 text-slate-400 hover:text-slate-200"
        data-testid="bubble-preset-trigger"
        title="Choose which readings the station bubbles show"
      >
        <SlidersHorizontal class="size-3" />
        <span>{{ presets.find(p => p.id === activePresetId)?.name || 'Custom' }}</span>
      </button>
    </PopoverTrigger>
    <PopoverContent class="w-72 p-3 space-y-3 text-xs" align="start">
      <div class="space-y-1" role="radiogroup" aria-label="Bubble presets">
        <div class="text-[11px] font-semibold text-muted-foreground">Presets</div>
        <div v-for="p in presets" :key="p.id" class="flex items-center justify-between gap-2">
          <button
            type="button"
            role="radio"
            :aria-checked="activePresetId === p.id"
            class="flex-1 text-left px-2 py-1 rounded-md hover:bg-muted"
            :class="activePresetId === p.id ? 'bg-muted font-semibold text-foreground' : 'text-muted-foreground'"
            @click="applyPreset(p.id)"
          >
            {{ p.name }}
          </button>
          <button
            v-if="!p.builtIn"
            type="button"
            class="p-1 rounded text-muted-foreground hover:text-destructive"
            :title="`Delete preset ${p.name}`"
            :disabled="saving"
            @click="deletePreset(p.id)"
          >
            <Trash2 class="size-3.5" />
          </button>
        </div>
      </div>

      <div class="space-y-1">
        <div class="text-[11px] font-semibold text-muted-foreground">Readings</div>
        <div class="flex flex-wrap gap-1.5">
          <button
            v-for="key in BUBBLE_FIELD_KEYS"
            :key="key"
            type="button"
            :aria-pressed="fields[key]"
            class="px-2 py-0.5 rounded-md border text-[11px]"
            :class="fields[key] ? 'border-primary bg-primary/10 text-foreground' : 'border-border text-muted-foreground'"
            @click="toggleField(key)"
          >
            {{ BUBBLE_FIELD_LABELS[key] }}
          </button>
        </div>
      </div>

      <form class="flex items-center gap-1.5" @submit.prevent="save">
        <input
          v-model="newName"
          :maxlength="MAX_PRESET_NAME_LENGTH"
          :disabled="!canSaveMore || saving"
          placeholder="Save current as…"
          aria-label="Preset name"
          class="flex-1 min-w-0 bg-background border border-input rounded-md px-2 py-1 text-xs"
        />
        <button type="submit" class="px-2 py-1 rounded-md bg-primary text-primary-foreground text-[11px] disabled:opacity-50" :disabled="!newName.trim() || !canSaveMore || saving">
          Save
        </button>
      </form>
      <p v-if="!canSaveMore" class="text-[11px] text-muted-foreground">Preset limit reached: delete one to save another.</p>
      <p v-if="error" class="text-[11px] text-destructive" role="alert">{{ error }}</p>
    </PopoverContent>
  </Popover>
</template>
