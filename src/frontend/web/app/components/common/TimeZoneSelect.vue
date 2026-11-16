<script setup lang="ts">
/**
 * IANA time-zone picker: the searchable combobox over every zone the browser knows
 * (`Intl.supportedValuesOf('timeZone')`), each with its current UTC offset. Type a city, a region
 * or an offset ("+05:30") to narrow the list. The value is the IANA id.
 *
 *   <TimeZoneSelect v-model="form.timeZone" id="org-time-zone" />
 */
import { computed } from 'vue'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { browserTimeZone } from '~/utils/lua/cronSchedule'
import { timeZoneSelectOptions } from '~/utils/timeZones'

const props = withDefaults(defineProps<{
  modelValue?: string | null
  id?: string
  disabled?: boolean
  size?: 'sm' | 'md'
  /** Offer "Use mine" (the viewer's own zone) next to the picker. */
  offerMine?: boolean
  ariaLabel?: string
}>(), { modelValue: 'UTC', id: undefined, disabled: false, size: 'md', offerMine: true, ariaLabel: 'Time zone' })

const emit = defineEmits<{ 'update:modelValue': [value: string] }>()

const options = computed(() => timeZoneSelectOptions(props.modelValue))
const mine = browserTimeZone()
</script>

<template>
  <div class="flex min-w-0 items-center gap-2" data-slot="time-zone-select">
    <SearchableSelect
      :id="id"
      :model-value="modelValue"
      :options="options"
      :disabled="disabled"
      :size="size"
      :aria-label="ariaLabel"
      placeholder="Select a time zone"
      search-placeholder="City, region or offset…"
      class="min-w-0 flex-1"
      data-testid="time-zone-select"
      @update:model-value="emit('update:modelValue', $event || 'UTC')"
    />
    <button
      v-if="offerMine && !disabled && modelValue !== mine"
      type="button"
      class="shrink-0 text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground"
      data-testid="time-zone-use-mine"
      @click="emit('update:modelValue', mine)"
    >Use mine</button>
  </div>
</template>
