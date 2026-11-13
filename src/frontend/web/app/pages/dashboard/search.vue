<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import type { LauncherAction, LauncherResult } from '~/types/launcher'
import { ENTITY_KINDS, MIN_ENTITY_QUERY_LENGTH, entitySearchUrl, readKindPage, type EntityKind } from '~/utils/launcher/entitySearch'
import { ENTITY_RESULT_MAPPERS } from '~/utils/launcher/entityResults'
import { ENTITY_PROVIDER_DEFS, entityEnv } from '~/utils/launcher/entityProviders'
import { useLauncher } from '~/composables/useLauncher'
import { useLauncherMatchContext } from '~/composables/useLauncherBuiltIns'

/**
 * "Show all" of a launcher query: every entity kind (or the one in `?kind=`) for `?q=`, paged per
 * kind through the backend's `offset` / `paging.<kind>.hasMore`. Rows offer the same actions as
 * the launcher. Works with a backend that does not page yet (no further page is offered then).
 */
definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const router = useRouter()
const { open } = useLauncher()
const { context, frecency } = useLauncherMatchContext()

const PAGE_SIZE = 20
/** `$fetch` with a plain string signature: its typed-route inference overflows on a computed URL. */
const fetchJson = $fetch as unknown as (url: string) => Promise<unknown>

const text = computed(() => String(route.query.q ?? '').trim())
const onlyKind = computed<EntityKind | null>(() => {
  const k = String(route.query.kind ?? '')
  return (ENTITY_KINDS as readonly string[]).includes(k) ? (k as EntityKind) : null
})
const draft = ref(text.value)

interface KindSection {
  kind: EntityKind
  label: string
  results: LauncherResult[]
  hasMore: boolean
  loading: boolean
  error: string
}

const sections = shallowRef<KindSection[]>([])
let generation = 0

const visibleDefs = computed(() => {
  const ctx = context()
  return ENTITY_PROVIDER_DEFS.filter(d => (!onlyKind.value || d.kind === onlyKind.value) && (!d.module || ctx.isModuleEnabled(d.module)))
})

const update = (kind: EntityKind, patch: Partial<KindSection>) => {
  sections.value = sections.value.map(s => (s.kind === kind ? { ...s, ...patch } : s))
}

const loadPage = async (kind: EntityKind, offset: number, run: number) => {
  update(kind, { loading: true, error: '' })
  try {
    const res = await fetchJson(entitySearchUrl(text.value, [kind], PAGE_SIZE, offset))
    if (run !== generation) return
    const page = readKindPage(res, kind, PAGE_SIZE, offset)
    const env = entityEnv({ ...context(), scoped: true })
    const mapped = page.rows.map(hit => ENTITY_RESULT_MAPPERS[kind](hit, env)).filter((r): r is LauncherResult => !!r)
    const current = sections.value.find(s => s.kind === kind)?.results ?? []
    const seen = new Set(current.map(r => r.id))
    const fresh = mapped.filter(r => !seen.has(r.id))
    // A backend without paging answers every offset with the first page: no new rows, no more pages.
    update(kind, { results: [...current, ...fresh], hasMore: page.hasMore && fresh.length > 0, loading: false })
  } catch {
    if (run !== generation) return
    update(kind, { loading: false, error: 'Search is unavailable right now.' })
  }
}

const search = () => {
  const run = ++generation
  sections.value = visibleDefs.value.map(d => ({ kind: d.kind, label: d.label, results: [], hasMore: false, loading: false, error: '' }))
  if (text.value.length < MIN_ENTITY_QUERY_LENGTH) return
  for (const def of visibleDefs.value) void loadPage(def.kind, 0, run)
}

watch([text, onlyKind], () => {
  draft.value = text.value
  search()
}, { immediate: true })

const submit = () => router.replace({ query: { ...route.query, q: draft.value.trim() || undefined } })
const setKind = (kind: EntityKind | null) => router.replace({ query: { ...route.query, kind: kind ?? undefined } })

const run = async (result: LauncherResult, action: LauncherAction | undefined) => {
  if (!action) return
  if (action.route) {
    frecency.record(result)
    await router.push(action.route)
  } else if (action.copy !== undefined) {
    await navigator.clipboard?.writeText(action.copy).catch(() => {})
  }
}

const total = computed(() => sections.value.reduce((n, s) => n + s.results.length, 0))
const busy = computed(() => sections.value.some(s => s.loading))
</script>

<template>
  <div class="mx-auto max-w-5xl space-y-6 pb-12">
    <div class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <div>
        <h1 class="text-lg font-semibold">Search results</h1>
        <p class="text-xs text-muted-foreground">All matches of a launcher query, page by page. <kbd class="font-mono">Ctrl/Cmd K</kbd> opens the launcher.</p>
      </div>
      <button type="button" class="self-start rounded-md border border-border px-3 py-1.5 text-xs hover:bg-muted" @click="open({ raw: text })">
        Open in launcher
      </button>
    </div>

    <form class="flex gap-2" role="search" @submit.prevent="submit">
      <input
        v-model="draft"
        type="search"
        aria-label="Search text"
        placeholder="Search stations, controllers, tickets, people, parts..."
        class="h-10 min-w-0 flex-1 rounded-lg border border-border bg-background px-3 text-sm outline-none focus:ring-2 focus:ring-ring/40"
        data-testid="search-page-input"
      />
      <button type="submit" class="rounded-lg bg-primary px-4 text-sm text-primary-foreground">Search</button>
    </form>

    <div class="flex flex-wrap gap-2" role="group" aria-label="Kind">
      <button
        type="button"
        class="rounded-full border px-3 py-1 text-xs"
        :class="!onlyKind ? 'border-primary bg-primary/10 text-primary' : 'border-border hover:bg-muted'"
        :aria-pressed="!onlyKind"
        @click="setKind(null)"
      >All</button>
      <button
        v-for="def in ENTITY_PROVIDER_DEFS"
        :key="def.kind"
        type="button"
        class="rounded-full border px-3 py-1 text-xs"
        :class="onlyKind === def.kind ? 'border-primary bg-primary/10 text-primary' : 'border-border hover:bg-muted'"
        :aria-pressed="onlyKind === def.kind"
        @click="setKind(def.kind)"
      >{{ def.label }}</button>
    </div>

    <p v-if="text.length < MIN_ENTITY_QUERY_LENGTH" class="text-sm text-muted-foreground">Type at least {{ MIN_ENTITY_QUERY_LENGTH }} characters.</p>
    <p v-else-if="!busy && total === 0" class="text-sm text-muted-foreground" data-testid="search-page-empty">No results for "{{ text }}".</p>

    <section v-for="section in sections" v-show="section.results.length || section.loading || section.error" :key="section.kind" :aria-label="section.label" class="space-y-2" :data-testid="`search-section-${section.kind}`">
      <h2 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">{{ section.label }} <span v-if="section.results.length">({{ section.results.length }}{{ section.hasMore ? '+' : '' }})</span></h2>
      <ul class="divide-y divide-border rounded-lg border border-border">
        <li v-for="result in section.results" :key="result.id" class="flex items-center gap-3 px-3 py-2">
          <Icon :name="result.icon" class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          <NuxtLink :to="result.actions[0]?.route || '#'" class="min-w-0 flex-1" @click.prevent="run(result, result.actions[0])">
            <div class="truncate text-sm font-medium">{{ result.title }}</div>
            <div v-if="result.subtitle" class="truncate text-xs text-muted-foreground">{{ result.subtitle }}</div>
          </NuxtLink>
          <span v-if="result.badge" class="hidden sm:inline shrink-0 rounded border border-border px-1.5 py-0.5 text-[10px]">{{ result.badge }}</span>
          <button
            v-for="action in result.actions.slice(1, 3).filter(a => a.route || a.copy !== undefined)"
            :key="action.id"
            type="button"
            class="hidden md:inline-flex shrink-0 items-center gap-1 rounded px-2 py-1 text-xs text-muted-foreground hover:bg-muted hover:text-foreground"
            @click="run(result, action)"
          >
            <Icon :name="action.icon || 'i-lucide-chevron-right'" class="size-3" aria-hidden="true" />{{ action.label }}
          </button>
        </li>
      </ul>
      <p v-if="section.error" class="text-xs text-destructive">{{ section.error }}</p>
      <button
        v-if="section.hasMore"
        type="button"
        class="rounded-md border border-border px-3 py-1.5 text-xs hover:bg-muted disabled:opacity-50"
        :disabled="section.loading"
        @click="loadPage(section.kind, section.results.length, generation)"
      >{{ section.loading ? 'Loading...' : 'Show more' }}</button>
      <p v-else-if="section.loading" class="text-xs text-muted-foreground">Loading...</p>
    </section>
  </div>
</template>
