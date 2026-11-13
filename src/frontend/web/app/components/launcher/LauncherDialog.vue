<script setup lang="ts">
import { onMounted, onUnmounted, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { Dialog, DialogContent, DialogDescription, DialogTitle } from '~/components/ui/dialog'
import LauncherPanel from '~/components/launcher/LauncherPanel.vue'
import { useLauncher } from '~/composables/useLauncher'
import { useLauncherBuiltIns } from '~/composables/useLauncherBuiltIns'
import { useLauncherProviders } from '~/composables/useLauncherProviders'
import type { LauncherEffects } from '~/composables/useLauncherSession'

/**
 * The global launcher, mounted once by the dashboard layout. Ctrl/Cmd+K anywhere and `/` outside
 * text fields open it; Esc closes it and the dialog returns focus to where it was. Centred on
 * wide screens, a full-screen sheet on phones. The panel is only rendered while open, so the
 * launcher costs nothing while live traffic updates the page under it.
 */
const router = useRouter()
const { isOpen, openRequest, open, close, setOpen } = useLauncher()
const { providers } = useLauncherProviders()
const { context, frecency } = useLauncherBuiltIns()
const panel = ref<InstanceType<typeof LauncherPanel> | null>(null)

const copyText = async (text: string) => {
  try {
    await navigator.clipboard.writeText(text)
    return true
  } catch {
    // Clipboard API unavailable (insecure context): fall back to a hidden textarea.
    try {
      const area = document.createElement('textarea')
      area.value = text
      area.style.position = 'fixed'
      area.style.opacity = '0'
      document.body.appendChild(area)
      area.select()
      const ok = document.execCommand('copy')
      document.body.removeChild(area)
      return ok
    } catch {
      return false
    }
  }
}

/** `$fetch` with a plain string signature: its typed-route inference overflows on a computed URL. */
const fetchJson = $fetch as unknown as <T>(url: string, options?: { method?: string; body?: unknown; signal?: AbortSignal }) => Promise<T>

const effects: LauncherEffects = {
  navigate: async (route, options) => {
    if (options?.newTab) {
      window.open(route, '_blank', 'noopener')
      return
    }
    await router.push(route)
  },
  copy: async (text) => {
    if (await copyText(text)) toast.success(`Copied ${text.length > 60 ? `${text.slice(0, 57)}...` : text}`)
    else toast.error('Could not copy to the clipboard.')
  },
  notify: (message, tone = 'success') => (tone === 'error' ? toast.error(message) : toast.success(message)),
  request: (url, options) => fetchJson(url, { method: options?.method ?? 'GET', body: options?.body, signal: options?.signal }),
  close,
  picked: result => frecency.record(result)
}

const isTextField = (el: EventTarget | null) => {
  const target = el as HTMLElement | null
  if (!target) return false
  const tag = target.tagName
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || target.isContentEditable
}

const onGlobalKeydown = (e: KeyboardEvent) => {
  if ((e.metaKey || e.ctrlKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === 'k') {
    e.preventDefault()
    if (isOpen.value) panel.value?.focusInput()
    else open()
    return
  }
  if (e.key === '/' && !e.ctrlKey && !e.metaKey && !e.altKey && !isOpen.value && !e.defaultPrevented && !isTextField(e.target)) {
    e.preventDefault()
    open()
  }
}

watch(isOpen, (value) => {
  if (value) void frecency.load()
})

onMounted(() => window.addEventListener('keydown', onGlobalKeydown, { capture: true }))
onUnmounted(() => window.removeEventListener('keydown', onGlobalKeydown, { capture: true }))
</script>

<template>
  <Dialog :open="isOpen" @update:open="setOpen">
    <DialogContent
      :show-close="false"
      class="flex flex-col gap-0 overflow-hidden p-0 motion-reduce:animate-none
        max-sm:inset-0 max-sm:h-[100dvh] max-sm:max-w-none max-sm:translate-x-0 max-sm:translate-y-0 max-sm:rounded-none max-sm:border-0
        sm:top-[12vh] sm:translate-y-0 sm:h-[min(560px,76vh)] sm:max-w-2xl lg:max-w-5xl"
    >
      <DialogTitle class="sr-only">Launcher</DialogTitle>
      <DialogDescription class="sr-only">Search stations, controllers, tickets, people, parts and pages, or run a command. Press question mark for keywords and shortcuts.</DialogDescription>
      <LauncherPanel
        ref="panel"
        :providers="providers"
        :context="context"
        :effects="effects"
        :initial-raw="openRequest.raw"
        :initial-scope="openRequest.scope"
        :open-nonce="openRequest.nonce"
      />
    </DialogContent>
  </Dialog>
</template>
