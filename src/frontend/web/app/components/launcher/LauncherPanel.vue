<script setup lang="ts">
import { computed, nextTick, onMounted, ref, toRef, useId, watch } from 'vue'
import type { LauncherMatchContext, LauncherProvider, LauncherScopeId } from '~/types/launcher'
import { useLauncherSession, type LauncherEffects } from '~/composables/useLauncherSession'
import LauncherResultRow from '~/components/launcher/LauncherResultRow.vue'
import LauncherPreview from '~/components/launcher/LauncherPreview.vue'

/**
 * The launcher itself: an ARIA combobox (input + listbox with `aria-activedescendant`), the scope
 * chip, grouped results, the action panel, the preview pane (wide screens) and the key hints.
 * It knows nothing about Nuxt: providers, match context and effects come in as props, which the
 * dialog (`LauncherDialog.vue`) wires to the router, the clipboard and the BFF.
 */
const props = withDefaults(defineProps<{
  providers: readonly LauncherProvider[]
  context: () => Omit<LauncherMatchContext, 'scoped'>
  effects: LauncherEffects
  initialRaw?: string
  initialScope?: LauncherScopeId | null
  /** Changes when the launcher is asked to open again with `initialRaw` / `initialScope`. */
  openNonce?: number
  debounceMs?: number
}>(), { initialRaw: '', initialScope: null, openNonce: 0, debounceMs: undefined })

const session = useLauncherSession({
  providers: toRef(props, 'providers'),
  context: props.context,
  effects: props.effects,
  debounceMs: props.debounceMs
})
const { raw, scopeInfo, pick, groups, results, active, activeIndex, loading, qr, actionPanelOpen, actionIndex, panelActions, state } = session

const uid = useId()
const listboxId = `launcher-listbox-${uid}`
const menuId = `launcher-actions-${uid}`
const optionId = (index: number) => `launcher-option-${uid}-${index}`
const actionId = (index: number) => `launcher-action-${uid}-${index}`

const input = ref<HTMLInputElement | null>(null)
const list = ref<HTMLElement | null>(null)

/** Index of a group's first row in the flat (keyboard) order. */
const groupOffsets = computed(() => {
  const offsets: number[] = []
  let n = 0
  for (const group of groups.value) {
    offsets.push(n)
    n += group.results.length
  }
  return offsets
})

const activeDescendant = computed(() => {
  if (actionPanelOpen.value) return panelActions.value.length ? actionId(actionIndex.value) : undefined
  return results.value.length ? optionId(activeIndex.value) : undefined
})

const placeholder = computed(() => {
  if (pick.value) return `${pick.value.label}: type to find one...`
  return scopeInfo.value?.placeholder ?? 'Search or run a command... (? for help)'
})

const chipLabel = computed(() => (pick.value ? `${pick.value.label} · ${scopeInfo.value?.label ?? ''}` : scopeInfo.value?.label ?? ''))

/** Announced to screen readers once the results settle. */
const announcement = computed(() => {
  if (loading.value) return ''
  const n = results.value.length
  if (n === 0) return state.value.query.text ? 'No results' : ''
  return `${n} result${n === 1 ? '' : 's'}${active.value ? `, ${active.value.title} selected` : ''}`
})

const emptyMessage = computed(() => {
  if (loading.value) return 'Searching...'
  const text = state.value.query.text
  if (state.value.failed.length > 0 && results.value.length === 0) return `Search is unavailable right now (${state.value.failed.join(', ')}).`
  if (!text) return session.scope.value ? `Type to search ${scopeInfo.value?.label.toLowerCase() ?? ''}.` : 'Type to search, > for commands, ? for help.'
  return `No results for "${text}".`
})

const onKeydown = (e: KeyboardEvent) => {
  if (session.handleKey(e)) {
    e.preventDefault()
    e.stopPropagation()
  }
}

/** Esc anywhere in the panel: close the action panel / QR first, the launcher after. */
const onRootKeydown = (e: KeyboardEvent) => {
  if (e.key !== 'Escape') return
  if (session.escape()) {
    e.preventDefault()
    e.stopPropagation()
    input.value?.focus()
  } else {
    props.effects.close()
  }
}

const pickAt = (index: number) => {
  session.select(index)
  void session.runPrimary(results.value[index] ?? null)
}

const focusInput = () => {
  input.value?.focus()
  input.value?.select()
}

watch(() => props.openNonce, () => {
  session.reset(props.initialRaw, props.initialScope)
  void nextTick(focusInput)
})

watch([activeIndex, actionPanelOpen, actionIndex], async () => {
  await nextTick()
  const id = activeDescendant.value
  if (!id) return
  document.getElementById(id)?.scrollIntoView?.({ block: 'nearest' })
})

onMounted(() => {
  session.reset(props.initialRaw, props.initialScope)
  void nextTick(focusInput)
})

defineExpose({ session, focusInput })
</script>

<template>
  <div class="flex h-full min-h-0 flex-col" data-testid="launcher" @keydown="onRootKeydown">
    <!-- Input row -->
    <div class="flex items-center gap-2 border-b border-border px-3 py-2.5">
      <Icon name="i-lucide-search" class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
      <span
        v-if="scopeInfo"
        class="inline-flex shrink-0 items-center gap-1 rounded-md border border-primary/30 bg-primary/10 px-2 py-0.5 text-xs font-medium text-primary"
        data-testid="launcher-scope"
      >
        <Icon :name="scopeInfo.icon" class="size-3" aria-hidden="true" />
        {{ chipLabel }}
      </span>
      <input
        ref="input"
        v-model="raw"
        type="text"
        role="combobox"
        aria-autocomplete="list"
        aria-expanded="true"
        :aria-controls="actionPanelOpen ? menuId : listboxId"
        :aria-activedescendant="activeDescendant"
        :aria-label="scopeInfo ? `Search ${scopeInfo.label}` : 'Launcher: search or run a command'"
        :placeholder="placeholder"
        autocomplete="off"
        autocapitalize="off"
        spellcheck="false"
        enterkeyhint="go"
        class="min-w-0 flex-1 bg-transparent text-base sm:text-sm outline-none placeholder:text-muted-foreground"
        data-testid="launcher-input"
        @keydown="onKeydown"
      />
      <Icon v-if="loading" name="i-lucide-loader-circle" class="size-4 shrink-0 animate-spin motion-reduce:animate-none text-muted-foreground" aria-hidden="true" />
      <button
        type="button"
        class="sm:hidden shrink-0 rounded px-2 py-1 text-xs text-muted-foreground hover:bg-muted"
        @click="effects.close()"
      >
        Cancel
      </button>
    </div>

    <div class="flex min-h-0 flex-1">
      <!-- Results -->
      <div ref="list" class="relative min-h-0 flex-1 overflow-y-auto overscroll-contain p-2">
        <div :id="listboxId" role="listbox" aria-label="Results" :class="actionPanelOpen ? 'opacity-60' : ''">
          <div
            v-for="(group, g) in groups"
            :key="group.providerId"
            role="group"
            :aria-labelledby="`${listboxId}-g${g}`"
            class="mb-1"
          >
            <div class="flex items-center justify-between px-3 pb-1 pt-2">
              <span :id="`${listboxId}-g${g}`" class="text-[11px] font-semibold uppercase tracking-wide text-muted-foreground">{{ group.label }}</span>
              <NuxtLink
                v-if="group.showAllRoute"
                :to="group.showAllRoute"
                tabindex="-1"
                class="text-[11px] text-primary hover:underline"
                @click="effects.close()"
              >Show all</NuxtLink>
            </div>
            <LauncherResultRow
              v-for="(result, r) in group.results"
              :key="result.id"
              :result="result"
              :option-id="optionId(groupOffsets[g]! + r)"
              :selected="groupOffsets[g]! + r === activeIndex"
              :position="groupOffsets[g]! + r + 1"
              @hover="session.select(groupOffsets[g]! + r)"
              @pick="pickAt(groupOffsets[g]! + r)"
            />
          </div>
        </div>
        <p v-if="results.length === 0" class="px-3 py-8 text-center text-sm text-muted-foreground" data-testid="launcher-empty">{{ emptyMessage }}</p>

        <!-- Action panel -->
        <div
          v-if="actionPanelOpen && active"
          :id="menuId"
          role="menu"
          :aria-label="`Actions for ${active.title}`"
          class="absolute bottom-2 right-2 z-10 w-72 max-w-[calc(100%-1rem)] rounded-lg border border-border bg-popover p-1 shadow-lg"
          data-testid="launcher-actions"
        >
          <div class="truncate px-2 py-1 text-[11px] font-semibold uppercase tracking-wide text-muted-foreground">{{ active.title }}</div>
          <div
            v-for="(action, a) in panelActions"
            :id="actionId(a)"
            :key="action.id"
            role="menuitem"
            :aria-selected="a === actionIndex"
            class="flex cursor-pointer items-center gap-2 rounded px-2 py-1.5 text-sm"
            :class="[a === actionIndex ? 'bg-accent text-accent-foreground' : 'hover:bg-muted/60', action.danger ? 'text-destructive' : '']"
            @mousemove="actionIndex = a"
            @click="session.runPanelAction(a)"
          >
            <Icon :name="action.icon || 'i-lucide-chevron-right'" class="size-3.5 shrink-0" aria-hidden="true" />
            <span class="flex-1 truncate">{{ action.label }}</span>
            <kbd v-if="a === 0" class="font-mono text-[10px] text-muted-foreground">Enter</kbd>
            <kbd v-else-if="a === 1" class="font-mono text-[10px] text-muted-foreground">Shift Enter</kbd>
          </div>
        </div>
      </div>

      <!-- Preview -->
      <div class="hidden w-80 shrink-0 border-l border-border lg:block">
        <LauncherPreview :result="active" :qr="qr" />
      </div>
    </div>

    <!-- Hints -->
    <div class="hidden sm:flex items-center gap-4 border-t border-border px-3 py-1.5 text-[11px] text-muted-foreground">
      <span><kbd class="font-mono">Enter</kbd> {{ active?.actions[0]?.label ?? 'open' }}</span>
      <span><kbd class="font-mono">Ctrl Enter</kbd> new tab</span>
      <span><kbd class="font-mono">Tab</kbd> actions</span>
      <span class="ml-auto"><kbd class="font-mono">?</kbd> help · <kbd class="font-mono">Esc</kbd> close</span>
      <span v-if="state.failed.length && results.length" class="text-amber-600 dark:text-amber-400">Unavailable: {{ state.failed.join(', ') }}</span>
    </div>
    <div role="status" aria-live="polite" class="sr-only" data-testid="launcher-status">{{ announcement }}</div>
  </div>
</template>
