<script setup lang="ts">
import { ref, onMounted, computed, watch } from 'vue'
import { useRoute } from 'vue-router'
import { toast } from 'vue-sonner'
import { Button } from '@/components/ui/button'
import { Badge } from '@/components/ui/badge'
import { useLuaExtensions } from '~/composables/useLuaExtensions'
import { useBrowserLua } from '~/composables/useBrowserLua'
import { clientScriptOf, type ClientLuaContextInput, type ClientLuaRunResult } from '~/utils/lua/browser/sandbox'
import type { LuaUiTargetZone, LuaUiExtension } from '~/types/lua'
import { SparklesIcon, AlertCircleIcon, CheckCircle2Icon, Loader2Icon, MonitorIcon } from 'lucide-vue-next'

/**
 * Renders the UI extensions Lua scripts registered for a zone. An extension with a `client_script` property runs
 * that script in the browser's read-only Lua sandbox (route / station / ticket context, `ui.toast`, `ui.badge`,
 * `fmt.*`; no network, no DOM): an action button runs it on click, a badge evaluates it to its label (false hides
 * it). Extensions without one use the server: action buttons invoke their server handler (the only path that may
 * write plant data).
 */
const props = withDefaults(
  defineProps<{
    zone: LuaUiTargetZone
    context?: Record<string, any>
    /** The station in view (allow-listed fields reach browser scripts as ctx.station). */
    station?: Record<string, unknown> | null
    /** The ticket in view (ctx.ticket). */
    ticket?: Record<string, unknown> | null
  }>(),
  {
    context: () => ({}),
    station: null,
    ticket: null
  }
)

const emit = defineEmits<{
  (e: 'actionInvoked', result: any): void
}>()

const { extensions, fetchExtensions, invokeAction } = useLuaExtensions()
const { runInBrowser } = useBrowserLua()
const route = useRoute()
const activeActionId = ref<string | null>(null)
const invocationFeedback = ref<{ id: string; success: boolean; message: string } | null>(null)
/** Results of badge client scripts: hidden, or a label / color override, plus badges the script added. */
const badgeOverrides = ref<Record<string, { hidden?: boolean; label?: string; color?: string }>>({})
const scriptBadges = ref<Array<{ key: string; label: string; color: string }>>([])

onMounted(async () => {
  await fetchExtensions(props.zone)
  await evaluateBadges()
})

const zoneExtensions = computed(() => extensions.value.filter(e => e.targetZone === props.zone))

const actionButtons = computed(() => zoneExtensions.value.filter(e => e.extensionType === 'ActionButton'))

const badges = computed(() => zoneExtensions.value
  .filter(e => e.extensionType === 'Badge' && !badgeOverrides.value[e.id]?.hidden)
  .map(e => ({ ...e, title: badgeOverrides.value[e.id]?.label ?? e.title })))

const banners = computed(() => zoneExtensions.value.filter(e => e.extensionType === 'BannerAlert'))

function clientContext(): ClientLuaContextInput {
  const station = props.station ?? (props.context?.machine_id ? { id: String(props.context.machine_id) } : null)
  return {
    route: { path: route?.path, name: route?.name, params: route?.params as Record<string, unknown>, query: route?.query as Record<string, unknown> },
    zone: props.zone,
    station,
    ticket: props.ticket
  }
}

function applyEffects(result: ClientLuaRunResult, source: string) {
  for (const t of result.effects.toasts) {
    const show = t.level === 'success' ? toast.success : t.level === 'warning' ? toast.warning : t.level === 'error' ? toast.error : toast.info
    show(t.message)
  }
  scriptBadges.value = [
    ...scriptBadges.value.filter(b => !b.key.startsWith(`${source}:`)),
    ...result.effects.badges.map((b, i) => ({ key: `${source}:${i}`, label: b.label, color: b.color }))
  ]
}

/** Runs the client scripts of badges (in the browser only; never on the server render). */
async function evaluateBadges() {
  if (typeof window === 'undefined') return
  const next: typeof badgeOverrides.value = {}
  for (const badge of zoneExtensions.value.filter(e => e.extensionType === 'Badge')) {
    const script = clientScriptOf(badge)
    if (!script) continue
    const result = await runInBrowser(script, clientContext())
    applyEffects(result, badge.id)
    if (!result.success) continue
    const value = result.returnValue as unknown
    if (value === false) next[badge.id] = { hidden: true }
    else if (typeof value === 'string') next[badge.id] = { label: value.slice(0, 60) }
    else if (value && typeof value === 'object' && typeof (value as { label?: unknown }).label === 'string') {
      next[badge.id] = { label: String((value as { label: string }).label).slice(0, 60) }
    }
  }
  badgeOverrides.value = next
}
watch(() => [props.station, props.ticket, route?.fullPath], () => { void evaluateBadges() })

/** Static classes per allowed badge color (Tailwind only generates classes it finds literally). */
const BADGE_CLASSES: Record<string, string> = {
  gray: 'border-slate-500/30 bg-slate-500/10 text-slate-500',
  blue: 'border-blue-500/30 bg-blue-500/10 text-blue-500',
  green: 'border-emerald-500/30 bg-emerald-500/10 text-emerald-500',
  amber: 'border-amber-500/30 bg-amber-500/10 text-amber-600',
  red: 'border-red-500/30 bg-red-500/10 text-red-500',
  indigo: 'border-indigo-500/30 bg-indigo-500/10 text-indigo-400',
  purple: 'border-purple-500/30 bg-purple-500/10 text-purple-500'
}

function feedbackText(returnValue: unknown, fallback: string) {
  if (typeof returnValue === 'string') return returnValue
  const status = (returnValue as { status?: unknown } | null)?.status
  return typeof status === 'string' ? status : fallback
}

async function handleActionClick(ext: LuaUiExtension) {
  activeActionId.value = ext.id
  invocationFeedback.value = null

  try {
    const script = clientScriptOf(ext)
    if (script) {
      const result = await runInBrowser(script, clientContext())
      applyEffects(result, ext.id)
      invocationFeedback.value = {
        id: ext.id,
        success: result.success,
        message: result.success ? feedbackText(result.returnValue, 'Ran in your browser') : (result.error || 'Execution failed')
      }
      emit('actionInvoked', result)
      return
    }
    const res = await invokeAction(ext.id, props.context)
    if (res.success) {
      invocationFeedback.value = {
        id: ext.id,
        success: true,
        message: feedbackText(res.returnValue, 'Action dispatched successfully via Lua')
      }
    } else {
      invocationFeedback.value = {
        id: ext.id,
        success: false,
        message: res.error || 'Execution failed'
      }
    }
    emit('actionInvoked', res)
  } finally {
    activeActionId.value = null
  }
}
</script>

<template>
  <div v-if="zoneExtensions.length > 0" class="dynamic-lua-extensions space-y-3">
    <!-- Dynamic Alert Banners -->
    <div v-if="banners.length > 0" class="space-y-2">
      <div
        v-for="b in banners"
        :key="b.id"
        class="flex items-start gap-3 rounded-lg border border-primary/20 bg-primary/5 p-3 text-primary text-sm"
      >
        <SparklesIcon class="h-4 w-4 shrink-0 mt-0.5" />
        <div>
          <h5 class="font-semibold leading-none tracking-tight mb-1">{{ b.title }}</h5>
          <div v-if="b.description" class="text-xs opacity-90">{{ b.description }}</div>
        </div>
      </div>
    </div>

    <!-- Dynamic Status Badges -->
    <div v-if="badges.length > 0 || scriptBadges.length > 0" class="flex flex-wrap items-center gap-2">
      <Badge
        v-for="badge in badges"
        :key="badge.id"
        variant="outline"
        class="border-indigo-500/30 bg-indigo-500/10 text-indigo-400 gap-1.5 py-0.5 px-2 text-xs font-medium"
      >
        <SparklesIcon class="h-3 w-3" />
        {{ badge.title }}
      </Badge>
      <Badge
        v-for="badge in scriptBadges"
        :key="badge.key"
        variant="outline"
        class="gap-1.5 py-0.5 px-2 text-xs font-medium"
        :class="BADGE_CLASSES[badge.color] ?? BADGE_CLASSES.blue"
        data-testid="lua-client-badge"
      >
        <MonitorIcon class="h-3 w-3" />
        {{ badge.label }}
      </Badge>
    </div>

    <!-- Dynamic Action Buttons -->
    <div v-if="actionButtons.length > 0" class="flex flex-wrap items-center gap-2">
      <Button
        v-for="btn in actionButtons"
        :key="btn.id"
        size="sm"
        variant="outline"
        class="border-dashed border-primary/40 hover:border-primary gap-1.5 text-xs h-8"
        :disabled="activeActionId === btn.id"
        @click="handleActionClick(btn)"
      >
        <Loader2Icon v-if="activeActionId === btn.id" class="h-3.5 w-3.5 animate-spin" />
        <MonitorIcon v-else-if="clientScriptOf(btn)" class="h-3.5 w-3.5 text-sky-500" />
        <SparklesIcon v-else class="h-3.5 w-3.5 text-primary" />
        <span>{{ btn.title }}</span>
      </Button>
    </div>

    <!-- Feedback Notice -->
    <div
      v-if="invocationFeedback"
      class="text-xs p-2 rounded-md flex items-center gap-2 transition-all duration-300"
      :class="invocationFeedback.success ? 'bg-emerald-500/10 text-emerald-400 border border-emerald-500/20' : 'bg-red-500/10 text-red-400 border border-red-500/20'"
    >
      <CheckCircle2Icon v-if="invocationFeedback.success" class="h-3.5 w-3.5 shrink-0" />
      <AlertCircleIcon v-else class="h-3.5 w-3.5 shrink-0" />
      <span>{{ invocationFeedback.message }}</span>
    </div>
  </div>
</template>
