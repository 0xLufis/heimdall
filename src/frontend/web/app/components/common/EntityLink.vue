<script setup lang="ts">
/**
 * A link to an entity's own page (station, controller, ticket, user, inventory item), built by
 * `utils/entityLinks.ts` so every cross-link in the app points at the same destination.
 *
 * Props
 *  - kind   'machine' | 'controller' | 'ticket' | 'user' | 'inventory'
 *  - id     entity id (a controller also resolves by hostname, a station by identifier)
 *  - name   used for the link when the id is missing, and as the text when no label / slot is given
 *  - label  link text (default: name, then id)
 *  - icon   show the kind's icon before the text
 *  - mono   monospace text (hostnames, ticket numbers)
 *  - plain  inherit the surrounding text colour (table cells); underlines on hover only
 * Renders plain text instead of a link when there is nothing to link to.
 */
import { computed } from 'vue'
import { Factory, Monitor, Ticket, User, Package } from 'lucide-vue-next'
import { buildEntityLink, type EntityLinkKind } from '~/utils/entityLinks'

const props = withDefaults(defineProps<{
  kind: Exclude<EntityLinkKind, 'telemetry'>
  id?: string | null
  name?: string | null
  label?: string | null
  icon?: boolean
  mono?: boolean
  plain?: boolean
}>(), { id: null, name: null, label: null, icon: false, mono: false, plain: false })

const ICONS = { machine: Factory, controller: Monitor, ticket: Ticket, user: User, inventory: Package }

const text = computed(() => props.label || props.name || props.id || '')
const to = computed(() => {
  if (!props.id && !(props.name && (props.kind === 'machine' || props.kind === 'controller'))) return null
  return buildEntityLink(props.kind, props.id, props.name)
})
</script>

<template>
  <component
    :is="to ? 'NuxtLink' : 'span'"
    v-bind="to ? { to } : {}"
    class="inline-flex items-center gap-1.5 min-w-0 max-w-full align-baseline rounded-sm"
    :class="[
      to ? (plain ? 'hover:underline focus-visible:outline-2 focus-visible:outline-ring' : 'text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground focus-visible:outline-2 focus-visible:outline-ring') : '',
      mono ? 'font-mono text-[13px]' : ''
    ]"
    :data-entity-link="kind"
  >
    <component :is="ICONS[kind]" v-if="icon" class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
    <span class="truncate"><slot>{{ text }}</slot></span>
  </component>
</template>
