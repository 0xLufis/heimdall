<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useBrowserLua } from '~/composables/useBrowserLua'
import type { LuaDiagnostic, LuaLintTarget } from '~/utils/lua/browser/lint'
import { CheckCircle2Icon, AlertTriangleIcon, InfoIcon, XCircleIcon } from 'lucide-vue-next'

/**
 * Lua source editor with instant diagnostics: the browser runtime (wasmoon, loaded lazily on the client) compiles
 * the code as you type and light lint rules flag sandbox-blocked libraries, unknown API calls, accidental globals
 * and Lua 5.3+ syntax the server runtime rejects. No server round-trip.
 */
const props = withDefaults(defineProps<{
  modelValue: string
  target?: LuaLintTarget
  rows?: number
}>(), { target: 'server', rows: 18 })

const emit = defineEmits<{
  (e: 'update:modelValue', value: string): void
  (e: 'diagnostics', diagnostics: LuaDiagnostic[]): void
}>()

const textarea = ref<HTMLTextAreaElement | null>(null)
const { diagnose, ready, loadError } = useBrowserLua()
const diagnostics = ref<LuaDiagnostic[]>([])
const checked = ref(false)

let timer: ReturnType<typeof setTimeout> | null = null
let seq = 0
async function check() {
  const current = ++seq
  const result = await diagnose(props.modelValue, props.target)
  if (current !== seq) return
  diagnostics.value = result
  checked.value = true
  emit('diagnostics', result)
}
function schedule() {
  if (timer) clearTimeout(timer)
  timer = setTimeout(check, 250)
}
watch(() => [props.modelValue, props.target], schedule)
onMounted(check)
onBeforeUnmount(() => { if (timer) clearTimeout(timer) })

const errors = computed(() => diagnostics.value.filter(d => d.severity === 'error'))
const others = computed(() => diagnostics.value.filter(d => d.severity !== 'error'))

/** Moves the caret to the start of `line` (1-based). */
function goToLine(line: number) {
  const el = textarea.value
  if (!el) return
  const lines = props.modelValue.split('\n')
  const offset = lines.slice(0, Math.max(0, line - 1)).reduce((sum, l) => sum + l.length + 1, 0)
  el.focus()
  el.setSelectionRange(offset, offset + (lines[line - 1]?.length ?? 0))
}

/** Inserts `snippet` at the caret (API reference). */
function insert(snippet: string) {
  const el = textarea.value
  const code = props.modelValue
  const start = el ? el.selectionStart : code.length
  const end = el ? el.selectionEnd : code.length
  emit('update:modelValue', code.slice(0, start) + snippet + code.slice(end))
  if (el) {
    const caret = start + snippet.length
    requestAnimationFrame(() => { el.focus(); el.setSelectionRange(caret, caret) })
  }
}

defineExpose({ insert, goToLine, check })
</script>

<template>
  <div>
    <textarea
      ref="textarea"
      :value="modelValue"
      :rows="rows"
      class="w-full resize-y border-none bg-muted/20 p-4 font-mono text-xs leading-relaxed text-foreground placeholder:text-muted-foreground focus:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-ring"
      placeholder="-- Write sandboxed Lua code here..."
      spellcheck="false"
      :aria-invalid="errors.length > 0"
      data-testid="lua-code-editor"
      @input="emit('update:modelValue', ($event.target as HTMLTextAreaElement).value)"
    ></textarea>
    <div class="border-t px-4 py-2 text-xs" data-testid="lua-diagnostics">
      <div v-if="!diagnostics.length && checked" class="flex items-center gap-2 text-emerald-500">
        <CheckCircle2Icon class="h-3.5 w-3.5" />
        <span>{{ ready ? 'Syntax OK' : 'No lint findings' }}<span class="text-muted-foreground"> · {{ ready ? 'checked in your browser (Lua 5.4)' : (loadError ? 'browser Lua unavailable, syntax checked on save' : 'loading browser Lua…') }}</span></span>
      </div>
      <ul v-else class="space-y-0.5">
        <li v-for="(d, i) in [...errors, ...others].slice(0, 8)" :key="i">
          <button
            type="button"
            class="flex w-full items-start gap-2 text-left hover:underline"
            :class="d.severity === 'error' ? 'text-red-500' : d.severity === 'warning' ? 'text-amber-600' : 'text-muted-foreground'"
            data-testid="lua-diagnostic"
            @click="goToLine(d.line)"
          >
            <XCircleIcon v-if="d.severity === 'error'" class="mt-0.5 h-3.5 w-3.5 shrink-0" />
            <AlertTriangleIcon v-else-if="d.severity === 'warning'" class="mt-0.5 h-3.5 w-3.5 shrink-0" />
            <InfoIcon v-else class="mt-0.5 h-3.5 w-3.5 shrink-0" />
            <span><span class="font-mono">line {{ d.line }}</span> · {{ d.message }}</span>
          </button>
        </li>
        <li v-if="diagnostics.length > 8" class="text-muted-foreground">… {{ diagnostics.length - 8 }} more</li>
      </ul>
    </div>
  </div>
</template>
