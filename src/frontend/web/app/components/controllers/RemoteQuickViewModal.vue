<script setup lang="ts">
import { ref, computed, onMounted, onUnmounted, watch, nextTick } from 'vue'
import type { IndustrialController } from '~/types/domain'
import { Dialog, DialogContent, DialogTitle, DialogDescription } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import RbacButton from '~/components/common/RbacButton.vue'
import RbacTooltip from '~/components/common/RbacTooltip.vue'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { createRfbClient } from '~/composables/useRfbClient'
import type RFB from '@novnc/novnc'
import {
  useControllerRemoteAccess,
  normalizeVncEndpoint,
  buildVncWebSocketUrl,
  buildGatewayWebSocketUrl,
  describeVncEndpoint,
  type VncEndpoint
} from '~/composables/useControllerRemoteAccess'
import {
  Monitor,
  ExternalLink,
  Copy,
  Check,
  RefreshCw,
  Maximize2,
  Lock,
  Radio,
  Sliders,
  ShieldCheck,
  Zap,
  Terminal,
  Settings2,
  AlertCircle,
  Play,
  Keyboard,
  Minimize2,
  Smartphone,
  X,
} from 'lucide-vue-next'
import { asFetchError } from '~/utils/fetchError'
import { damewareLaunchUri, rdpProfile, remoteClientHost } from '~/utils/remoteClientHost'

const props = defineProps<{
  controller: IndustrialController | null
  open: boolean
}>()

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
}>()

const { canExecuteRemote, canManageEndpoints } = useRbacPermission()
const { fetchRemoteAccess, saveVncEndpoint, clearVncEndpoint } = useControllerRemoteAccess()

/** `runtimeConfig.public.remoteDesktopGateway` (HEIMDALL_REMOTE_DESKTOP_GATEWAY); off outside a Nuxt app. */
function remoteDesktopGatewayEnabled(): boolean {
  try {
    return useRuntimeConfig().public.remoteDesktopGateway === true
  } catch {
    return false
  }
}

type RemoteProvider = 'vnc' | 'dameware' | 'rdp'
const activeProvider = ref<RemoteProvider>('vnc')
const isCopied = ref(false)
const isConnected = ref(false)
const isReadOnly = ref(true)
const isFullscreen = ref(false)
const damewarePort = ref(6129)
const rdpPort = ref(3389)
const latencyMs = ref(18)

// VNC & RFB State
type VncMode = 'live' | 'simulation'
type ConnectionState = 'disconnected' | 'connecting' | 'credentials' | 'connected' | 'error'
const vncMode = ref<VncMode>('live')
const connectionState = ref<ConnectionState>('disconnected')
const errorMessage = ref('')
const desktopName = ref('')
const showSettings = ref(false)

// Credentials the VNC server asks for (noVNC `credentialsrequired`: VNC authentication wants a password,
// Plain / ARD / MSLogonII also a user name, XVP a target). Kept only until they are sent.
type CredentialType = 'username' | 'password' | 'target'
const credentialTypes = ref<CredentialType[]>([])
const vncUsername = ref('')
const vncPassword = ref('')
const vncTarget = ref('')
/** A handshake that neither connects nor fails nor asks for credentials in this time is reported as failed. */
const CONNECT_TIMEOUT_MS = 20_000
let connectTimer: ReturnType<typeof setTimeout> | null = null
let connectTarget = ''

// Connection parameters. They are resolved from the controller's own remote-access link
// (backend: ClientPc/{id}/remote-access); nothing here points at a shared default machine.
type LinkState = 'idle' | 'resolving' | 'linked' | 'unlinked' | 'error'
const linkState = ref<LinkState>('idle')
const linkedEndpoint = ref<VncEndpoint | null>(null)
const linkError = ref('')
const isSavingLink = ref(false)
const vncHost = ref('')
const vncPort = ref<number | null>(null)
const vncPath = ref('websockify')
const vncSecure = ref(false)
// Bumped whenever the target controller changes so a late response for the previous one is dropped.
let resolveGeneration = 0

const pageHostname = () => (typeof window !== 'undefined' ? window.location.hostname : '')

/** Endpoint currently entered in the form (linked values or operator edits); null when incomplete. */
const formEndpoint = computed<VncEndpoint | null>(() =>
  normalizeVncEndpoint({ host: vncHost.value, port: vncPort.value, path: vncPath.value, secure: vncSecure.value })
)
const endpointLabel = computed(() => describeVncEndpoint(formEndpoint.value, pageHostname()))
const hasUnsavedEndpoint = computed(() => {
  const form = formEndpoint.value
  const linked = linkedEndpoint.value
  if (!form) return false
  if (!linked) return true
  return form.host !== linked.host || form.port !== linked.port || form.path !== linked.path || form.secure !== linked.secure
})
/** Fleet-store controllers carry the flag under `telemetry`; ad-hoc objects carry it directly. */
const isControllerOnline = computed(() => Boolean(props.controller?.telemetry?.isOnline ?? (props.controller as any)?.isOnline))
/** The controller's own reported address (IP address, else host name), as shown. */
const targetAddress = computed(() => props.controller?.ipAddress || props.controller?.hostname || '')
/** The address the native clients (DameWare / RDP) get: only a plain IP address or host name (ui-05). */
const nativeClientHost = computed(() => remoteClientHost(props.controller?.ipAddress, props.controller?.hostname))
/** Shown when the reported address is unusable for the native clients (control characters made visible). */
const unusableAddress = computed(() => (targetAddress.value && !nativeClientHost.value ? JSON.stringify(targetAddress.value).slice(0, 120) : ''))

// DOM references
const vncContainerRef = ref<HTMLDivElement | null>(null)
const viewportWrapperRef = ref<HTMLDivElement | null>(null)

const toggleFullscreen = async () => {
  if (typeof document === 'undefined') return
  if (!document.fullscreenElement) {
    if (viewportWrapperRef.value && viewportWrapperRef.value.requestFullscreen) {
      try {
        await viewportWrapperRef.value.requestFullscreen()
        isFullscreen.value = true
        return
      } catch {
        // Fallback to CSS expanded mode
      }
    }
    isFullscreen.value = !isFullscreen.value
  } else {
    try {
      await document.exitFullscreen()
    } catch {
      // Not in fullscreen (or the browser refused): nothing to undo.
    }
    isFullscreen.value = false
  }
}
const vncCanvasRef = ref<HTMLCanvasElement | null>(null)

let rfbInstance: RFB | null = null
let animationFrameId: number | null = null
// Bumped by every connect and disconnect: a connect that finds it changed after one of its awaits (the dialog
// closed, the tab or controller changed, another connect started) drops what it created instead of keeping
// a session nobody tracks.
let connectGeneration = 0

const applyEndpointToForm = (endpoint: VncEndpoint | null) => {
  linkedEndpoint.value = endpoint
  vncHost.value = endpoint?.host || ''
  vncPort.value = endpoint?.port ?? null
  vncPath.value = endpoint?.path || 'websockify'
  vncSecure.value = endpoint?.secure ?? false
}

/** Resolves the VNC endpoint linked to the current controller. Returns true when one is linked. */
const resolveEndpoint = async (): Promise<boolean> => {
  const generation = ++resolveGeneration
  const controllerId = props.controller?.id
  applyEndpointToForm(null)
  linkError.value = ''
  if (!controllerId) {
    linkState.value = 'unlinked'
    return false
  }

  linkState.value = 'resolving'
  try {
    const access = await fetchRemoteAccess(controllerId)
    if (generation !== resolveGeneration) return false
    applyEndpointToForm(access.vnc)
    linkState.value = access.vnc ? 'linked' : 'unlinked'
    if (!access.vnc) showSettings.value = canManageEndpoints.value
    return !!access.vnc
  } catch (caught) {
    const err = asFetchError(caught)
    if (generation !== resolveGeneration) return false
    linkState.value = 'error'
    linkError.value = err?.data?.message || err?.message || 'Could not resolve the remote access link for this controller.'
    return false
  }
}

const handleSaveLink = async () => {
  const controllerId = props.controller?.id
  const endpoint = formEndpoint.value
  if (!controllerId || !endpoint || !canManageEndpoints.value) return
  isSavingLink.value = true
  linkError.value = ''
  try {
    const access = await saveVncEndpoint(controllerId, endpoint)
    applyEndpointToForm(access.vnc)
    linkState.value = access.vnc ? 'linked' : 'unlinked'
  } catch (caught) {
    const err = asFetchError(caught)
    linkError.value = err?.data?.message || err?.message || 'Could not save the endpoint link.'
  } finally {
    isSavingLink.value = false
  }
}

const handleUnlink = async () => {
  const controllerId = props.controller?.id
  if (!controllerId || !canManageEndpoints.value) return
  isSavingLink.value = true
  linkError.value = ''
  try {
    await clearVncEndpoint(controllerId)
    disconnectRfb()
    applyEndpointToForm(null)
    linkState.value = 'unlinked'
  } catch (caught) {
    const err = asFetchError(caught)
    linkError.value = err?.data?.message || err?.message || 'Could not remove the endpoint link.'
  } finally {
    isSavingLink.value = false
  }
}

// Deep-link URIs: built only from a plain IP address or host name (never from what else an agent reports).
const damewareUri = computed(() => damewareLaunchUri(nativeClientHost.value, damewarePort.value))

const rdpDownloadContent = computed(() => rdpProfile(nativeClientHost.value, rdpPort.value))

const handleCopyDamewareUri = async () => {
  if (!damewareUri.value) return
  try {
    await navigator.clipboard.writeText(damewareUri.value)
    isCopied.value = true
    setTimeout(() => {
      isCopied.value = false
    }, 2000)
  } catch {
    // Fallback
  }
}

const handleDownloadRdp = () => {
  if (!rdpDownloadContent.value) return
  const blob = new Blob([rdpDownloadContent.value], { type: 'application/x-rdp' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `${props.controller?.name || 'controller'}_remote.rdp`
  document.body.appendChild(a)
  a.click()
  document.body.removeChild(a)
  URL.revokeObjectURL(url)
}

const handleLaunchDameware = () => {
  if (typeof window !== 'undefined' && damewareUri.value) {
    window.location.href = damewareUri.value
  }
}

// ==========================================
// RFB / VNC Live Connection Handling
// ==========================================
const clearConnectTimer = () => {
  if (connectTimer !== null) {
    clearTimeout(connectTimer)
    connectTimer = null
  }
}

const startConnectTimer = () => {
  clearConnectTimer()
  connectTimer = setTimeout(() => {
    connectTimer = null
    if (connectionState.value !== 'connecting') return
    disconnectRfb()
    connectionState.value = 'error'
    errorMessage.value = `The VNC server at ${connectTarget} did not complete the connection within ${CONNECT_TIMEOUT_MS / 1000} s.`
  }, CONNECT_TIMEOUT_MS)
}

/** Forgets entered credentials (they are never kept beyond the attempt they were entered for). */
const clearCredentials = () => {
  credentialTypes.value = []
  vncPassword.value = ''
  vncTarget.value = ''
}

const disconnectRfb = () => {
  connectGeneration++
  clearConnectTimer()
  clearCredentials()
  if (rfbInstance) {
    try {
      rfbInstance.disconnect()
    } catch {
      // Ignore disconnect errors
    }
    rfbInstance = null
  }
  if (vncContainerRef.value) {
    vncContainerRef.value.innerHTML = ''
  }
  connectionState.value = 'disconnected'
  isConnected.value = false
}

/** Sends what the VNC server asked for and goes on connecting. */
const submitCredentials = () => {
  if (!rfbInstance || connectionState.value !== 'credentials') return
  const types = credentialTypes.value
  const credentials: { username?: string; password?: string; target?: string } = {}
  if (types.includes('username')) credentials.username = vncUsername.value
  if (types.includes('password')) credentials.password = vncPassword.value
  if (types.includes('target')) credentials.target = vncTarget.value
  clearCredentials()
  connectionState.value = 'connecting'
  startConnectTimer()
  rfbInstance.sendCredentials(credentials)
}

const cancelCredentials = () => {
  disconnectRfb()
  connectionState.value = 'error'
  errorMessage.value = `The VNC server at ${connectTarget} needs credentials; none were sent.`
}

const connectRfb = async () => {
  if (typeof window === 'undefined') return
  disconnectRfb()
  const generation = ++connectGeneration
  /** Still the connect the dialog wants after an await: nothing closed, switched or reconnected meanwhile. */
  const stillWanted = () => generation === connectGeneration && props.open && activeProvider.value === 'vnc' && vncMode.value === 'live'

  connectionState.value = 'connecting'
  errorMessage.value = ''
  desktopName.value = ''

  await nextTick()
  if (!stillWanted()) return
  const container = vncContainerRef.value
  if (!container) {
    connectionState.value = 'error'
    errorMessage.value = 'Target display container not ready.'
    return
  }

  const endpoint = formEndpoint.value
  if (!endpoint) {
    connectionState.value = 'error'
    errorMessage.value = linkState.value === 'unlinked'
      ? `No VNC endpoint is linked to ${props.controller?.name || 'this controller'}.`
      : 'The VNC endpoint is incomplete: a port between 1 and 65535 is required.'
    return
  }
  // Through the BFF relay when the deployment enables it (controllers on OT VLANs stay unexposed);
  // the relay connects to the endpoint stored for this controller, not to the form's values.
  const viaGateway = remoteDesktopGatewayEnabled() && !!props.controller?.id
  const wsUrl = viaGateway
    ? buildGatewayWebSocketUrl(props.controller!.id, window.location)
    : buildVncWebSocketUrl(endpoint, window.location)
  const target = viaGateway
    ? `gateway → ${describeVncEndpoint(endpoint, window.location.hostname)}`
    : describeVncEndpoint(endpoint, window.location.hostname)

  try {
    const rfb = await createRfbClient(container, wsUrl, {
      wsProtocols: ['binary']
    })
    // The noVNC chunk may take a while on the first use: the client already connects, so drop it when stale.
    if (!stillWanted()) {
      try {
        rfb.disconnect()
      } catch {
        // Not connected yet.
      }
      return
    }

    rfb.scaleViewport = true
    rfb.resizeSession = false
    rfb.clipViewport = false
    rfb.viewOnly = isReadOnly.value || !canExecuteRemote.value
    rfb.focusOnClick = true

    // Events of a client that was replaced or disconnected meanwhile change nothing.
    rfb.addEventListener('connect', () => {
      if (rfb !== rfbInstance) return
      clearConnectTimer()
      connectionState.value = 'connected'
      isConnected.value = true
      errorMessage.value = ''
    })

    rfb.addEventListener('disconnect', (e) => {
      if (rfb !== rfbInstance) return
      clearConnectTimer()
      clearCredentials()
      connectionState.value = 'disconnected'
      isConnected.value = false
      if (!e.detail.clean) {
        connectionState.value = 'error'
        errorMessage.value = `VNC stream at ${target} closed or is unreachable.`
      }
    })

    rfb.addEventListener('securityfailure', (e) => {
      if (rfb !== rfbInstance) return
      clearConnectTimer()
      clearCredentials()
      connectionState.value = 'error'
      isConnected.value = false
      errorMessage.value = `VNC security negotiation failed: ${e.detail.reason || 'the server refused the credentials or the security type'}`
    })

    rfb.addEventListener('credentialsrequired', (e) => {
      if (rfb !== rfbInstance) return
      clearConnectTimer()
      const types = (e.detail?.types ?? []).filter((t): t is CredentialType => t === 'username' || t === 'password' || t === 'target')
      credentialTypes.value = types.length > 0 ? types : ['password']
      connectionState.value = 'credentials'
    })

    rfb.addEventListener('desktopname', (e) => {
      if (rfb !== rfbInstance) return
      desktopName.value = e.detail.name || ''
    })

    rfbInstance = rfb
    connectTarget = target
    startConnectTimer()
  } catch (caught) {
    if (!stillWanted()) return
    const err = asFetchError(caught)
    connectionState.value = 'error'
    isConnected.value = false
    errorMessage.value = err?.message || 'Failed to initialize @novnc/novnc RFB client.'
  }
}

const handleSendCtrlAltDel = () => {
  if (rfbInstance && connectionState.value === 'connected') {
    rfbInstance.sendCtrlAltDel()
  }
}

const handleToggleReadOnly = () => {
  isReadOnly.value = !isReadOnly.value
  if (rfbInstance) {
    rfbInstance.viewOnly = isReadOnly.value || !canExecuteRemote.value
  }
}

const handleSwitchToSimulation = () => {
  disconnectRfb()
  vncMode.value = 'simulation'
  startLoop()
}

const handleSwitchToLive = () => {
  stopLoop()
  vncMode.value = 'live'
  if (formEndpoint.value) connectRfb()
}

/** (Re)starts the VNC tab for the current controller: resolve its link, then connect to it. */
const startVncSession = async () => {
  disconnectRfb()
  stopLoop()
  const linked = await resolveEndpoint()
  if (!props.open || activeProvider.value !== 'vnc') return
  if (vncMode.value === 'simulation') {
    setTimeout(startLoop, 100)
  } else if (linked) {
    await connectRfb()
  }
}

// ==========================================
// Canvas simulation for VNC viewport (Fallback)
// ==========================================
const drawVncFrame = () => {
  const canvas = vncCanvasRef.value
  if (!canvas) return
  const ctx = canvas.getContext('2d')
  if (!ctx) return

  const width = canvas.width
  const height = canvas.height

  // Background
  ctx.fillStyle = '#0c0e12'
  ctx.fillRect(0, 0, width, height)

  // Subtle grid
  ctx.strokeStyle = '#232730'
  ctx.lineWidth = 1
  for (let x = 0; x < width; x += 40) {
    ctx.beginPath()
    ctx.moveTo(x, 0)
    ctx.lineTo(x, height)
    ctx.stroke()
  }
  for (let y = 0; y < height; y += 40) {
    ctx.beginPath()
    ctx.moveTo(0, y)
    ctx.lineTo(width, y)
    ctx.stroke()
  }

  // Windows-style / TwinCAT taskbar at bottom
  ctx.fillStyle = '#15181e'
  ctx.fillRect(0, height - 32, width, 32)
  ctx.strokeStyle = '#282d37'
  ctx.beginPath()
  ctx.moveTo(0, height - 32)
  ctx.lineTo(width, height - 32)
  ctx.stroke()

  // Start button
  ctx.fillStyle = '#445847'
  ctx.fillRect(4, height - 28, 60, 24)
  ctx.fillStyle = '#ffffff'
  ctx.font = '10px Inter, sans-serif'
  ctx.fillText('START', 18, height - 12)

  // Active HMI / TwinCAT Window
  const winX = 40
  const winY = 30
  const winW = width - 80
  const winH = height - 80

  ctx.fillStyle = '#1a1e24'
  ctx.fillRect(winX, winY, winW, winH)
  ctx.strokeStyle = '#383e44'
  ctx.strokeRect(winX, winY, winW, winH)

  // Window title bar
  ctx.fillStyle = '#282d37'
  ctx.fillRect(winX, winY, winW, 26)
  ctx.fillStyle = '#e2e8f0'
  ctx.font = 'bold 11px Inter, sans-serif'
  ctx.fillText(`Beckhoff TwinCAT PLC Runtime - ${props.controller?.name || 'IPC'} [RUN MODE]`, winX + 12, winY + 18)

  // Inner viewport contents
  ctx.fillStyle = '#0e1014'
  ctx.fillRect(winX + 8, winY + 34, winW - 16, winH - 42)

  // Process status lines
  ctx.fillStyle = '#768f79'
  ctx.font = '11px monospace'
  ctx.fillText(`Host: ${props.controller?.name} | IP: ${props.controller?.ipAddress} | OS: ${props.controller?.osVersion || 'Windows 10 IoT'}`, winX + 16, winY + 56)
  ctx.fillStyle = '#4ade80'
  ctx.fillText(`Simulated viewport (no live session) | Endpoint: ${endpointLabel.value}`, winX + 16, winY + 76)
  ctx.fillStyle = '#828a94'
  ctx.fillText(`IO Link Master: Channel 01..16 Active | Real-Time Latency: ${latencyMs.value} ms`, winX + 16, winY + 96)

  // Memory & task gauge bar
  ctx.fillStyle = '#232730'
  ctx.fillRect(winX + 16, winY + 115, winW - 32, 14)
  const loadFill = Math.min((winW - 32) * 0.42, winW - 32)
  ctx.fillStyle = '#57715b'
  ctx.fillRect(winX + 16, winY + 115, loadFill, 14)

  ctx.fillStyle = '#f8fafc'
  ctx.font = '9px monospace'
  ctx.fillText('Task 1 (RealTime Cycle 1ms): 42.4% CPU Load', winX + 22, winY + 126)

  // Read-only watermark badge
  if (isReadOnly.value) {
    ctx.fillStyle = 'rgba(21, 24, 30, 0.85)'
    ctx.fillRect(width - 170, 10, 160, 24)
    ctx.strokeStyle = '#383e44'
    ctx.strokeRect(width - 170, 10, 160, 24)
    ctx.fillStyle = '#f59e0b'
    ctx.font = '10px Inter, sans-serif'
    ctx.fillText('🔒 READ-ONLY VIEWPORT', width - 158, 26)
  }

  // Clock
  const now = new Date().toLocaleTimeString()
  ctx.fillStyle = '#94a3b8'
  ctx.font = '10px monospace'
  ctx.fillText(now, width - 70, height - 12)
}

const startLoop = () => {
  if (typeof window === 'undefined') return
  stopLoop()
  const loop = () => {
    drawVncFrame()
    animationFrameId = requestAnimationFrame(loop)
  }
  animationFrameId = requestAnimationFrame(loop)
}

const stopLoop = () => {
  if (animationFrameId !== null) {
    cancelAnimationFrame(animationFrameId)
    animationFrameId = null
  }
}

// Lifecycle watcher
watch(() => props.open, (newVal) => {
  if (newVal) {
    startVncSession()
  } else {
    resolveGeneration++
    disconnectRfb()
    stopLoop()
  }
})

// A different controller in the same dialog must never keep showing the previous one's desktop.
watch(() => props.controller?.id, (newId, oldId) => {
  if (newId === oldId) return
  if (props.open) {
    startVncSession()
  } else {
    resolveGeneration++
    applyEndpointToForm(null)
    linkState.value = 'idle'
  }
})

watch(() => activeProvider.value, (newVal) => {
  if (newVal === 'vnc' && props.open) {
    if (vncMode.value === 'simulation') {
      setTimeout(startLoop, 100)
    } else if (formEndpoint.value) {
      connectRfb()
    }
  } else {
    disconnectRfb()
    stopLoop()
  }
})

const handleFullscreenChange = () => {
  if (typeof document !== 'undefined') {
    isFullscreen.value = !!document.fullscreenElement
  }
}

onMounted(() => {
  if (typeof document !== 'undefined') {
    document.addEventListener('fullscreenchange', handleFullscreenChange)
  }
  if (props.open) startVncSession()
})

onUnmounted(() => {
  if (typeof document !== 'undefined') {
    document.removeEventListener('fullscreenchange', handleFullscreenChange)
  }
  resolveGeneration++
  disconnectRfb()
  stopLoop()
})
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent
      v-if="controller"
      :show-close="false"
      :class="[
        isFullscreen ? 'fixed inset-0 w-screen h-screen max-w-none max-h-none rounded-none z-50 p-0 m-0 flex flex-col' : 'w-[95vw] sm:max-w-5xl lg:max-w-6xl max-h-[92vh] flex flex-col',
        'bg-card border-border text-foreground overflow-hidden rounded-lg transition-colors'
      ]"
    >
      <!-- Dialog Header -->
      <div class="px-6 pt-5 pb-4 border-b border-border bg-muted/30 flex items-center justify-between flex-wrap gap-3">
        <div class="flex items-center gap-3">
          <Monitor class="w-5 h-5 shrink-0 text-muted-foreground" />
          <div>
            <DialogTitle class="text-base font-semibold text-foreground flex items-center gap-2">
              <span>{{ controller.name }}</span>
              <Badge variant="outline" class="text-2xs font-mono border-border bg-muted text-muted-foreground">
                {{ targetAddress || 'no address' }}
              </Badge>
              <Badge
                :class="isControllerOnline ? 'bg-emerald-500/10 text-emerald-600 dark:text-emerald-400 border-emerald-500/30' : 'bg-destructive/10 text-destructive border-destructive/30'"
                class="text-2xs border"
              >
                {{ isControllerOnline ? 'Online' : 'Offline' }}
              </Badge>
            </DialogTitle>
            <DialogDescription class="text-xs text-muted-foreground mt-0.5">
              Remote Control & In-Browser Viewport (VNC / DameWare MRC / RDP)
            </DialogDescription>
          </div>
        </div>

        <div class="flex items-center gap-2">
          <!-- Provider Switcher Tabs -->
          <div class="flex items-center bg-background p-1 rounded-lg border border-border text-xs font-medium">
            <button
              type="button"
              @click="activeProvider = 'vnc'"
              :class="activeProvider === 'vnc' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
              class="px-3 py-1 rounded-md transition-colors flex items-center gap-1.5 cursor-pointer"
            >
              <Zap class="w-3 h-3" />
              <span>HTML5 VNC</span>
            </button>
            <button
              type="button"
              @click="activeProvider = 'dameware'"
              :class="activeProvider === 'dameware' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
              class="px-3 py-1 rounded-md transition-colors flex items-center gap-1.5 cursor-pointer"
            >
              <Radio class="w-3 h-3" />
              <span>DameWare MRC</span>
            </button>
            <button
              type="button"
              @click="activeProvider = 'rdp'"
              :class="activeProvider === 'rdp' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
              class="px-3 py-1 rounded-md transition-colors flex items-center gap-1.5 cursor-pointer"
            >
              <Terminal class="w-3 h-3" />
              <span>RDP</span>
            </button>
          </div>

          <button
            type="button"
            @click="emit('update:open', false)"
            class="p-2 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted/80 transition-colors cursor-pointer"
            title="Close session"
          >
            <X class="w-4 h-4" />
          </button>
        </div>
      </div>

      <!-- Unauthorized Alert when user lacks canExecuteRemote -->
      <div v-if="!canExecuteRemote" class="p-4 mx-6 mt-4 rounded-lg bg-amber-500/10 border border-amber-500/30 flex items-center gap-3">
        <Lock class="w-4 h-4 text-amber-600 dark:text-amber-400 shrink-0" />
        <div class="text-xs text-amber-900 dark:text-amber-200">
          <span class="font-semibold">Restricted Operational Privilege:</span> Remote session interaction requires
          <code class="px-1 py-0.5 bg-amber-500/15 rounded text-amber-800 dark:text-amber-300 font-mono">canExecuteRemote</code>
          (Technician or System Administrator role). Active sessions run in read-only audit mode.
        </div>
      </div>

      <!-- Main Body Container -->
      <div class="p-6 space-y-4">
        <!-- PROVIDER 1: HTML5 VNC VIEWPORT -->
        <template v-if="activeProvider === 'vnc'">
          <!-- Viewport Controls Toolbar -->
          <div class="flex items-center justify-between p-2.5 rounded-lg bg-card border border-border text-xs text-foreground flex-wrap gap-2">
            <div class="flex items-center gap-3 flex-wrap">
              <!-- Live State Indicator Badge -->
              <div v-if="vncMode === 'live'" class="flex items-center gap-2">
                <template v-if="connectionState === 'connected'">
                  <span class="size-2 rounded-full bg-emerald-500 dark:bg-emerald-400"></span>
                  <span class="font-mono text-emerald-600 dark:text-emerald-400 text-2xs font-semibold">RFB 3.8 Connected</span>
                  <span v-if="desktopName" class="text-muted-foreground text-2xs font-mono">({{ desktopName }})</span>
                </template>
                <template v-else-if="connectionState === 'connecting'">
                  <span class="size-2 rounded-full bg-amber-500 dark:bg-amber-400"></span>
                  <span class="font-mono text-amber-600 dark:text-amber-300 text-2xs">Connecting {{ endpointLabel }}...</span>
                </template>
                <template v-else-if="connectionState === 'credentials'">
                  <span class="size-2 rounded-full bg-amber-500 dark:bg-amber-400"></span>
                  <span class="font-mono text-amber-600 dark:text-amber-300 text-2xs">Waiting for VNC credentials</span>
                </template>
                <template v-else-if="connectionState === 'error'">
                  <span class="size-2 rounded-full bg-rose-500"></span>
                  <span class="font-mono text-rose-600 dark:text-rose-400 text-2xs">VNC Connection Failed</span>
                </template>
                <template v-else-if="linkState === 'resolving'">
                  <span class="size-2 rounded-full bg-amber-500 dark:bg-amber-400"></span>
                  <span class="font-mono text-amber-600 dark:text-amber-300 text-2xs">Resolving endpoint...</span>
                </template>
                <template v-else-if="linkState === 'unlinked' && !formEndpoint">
                  <span class="size-2 rounded-full bg-muted-foreground"></span>
                  <span class="font-mono text-muted-foreground text-2xs">No endpoint linked</span>
                </template>
                <template v-else>
                  <span class="size-2 rounded-full bg-muted-foreground"></span>
                  <span class="font-mono text-muted-foreground text-2xs">Disconnected</span>
                </template>
                <span
                  v-if="formEndpoint && connectionState !== 'connecting'"
                  class="font-mono text-2xs text-muted-foreground hidden md:inline"
                  :title="hasUnsavedEndpoint ? 'Endpoint entered for this session (not saved to the controller)' : 'Endpoint linked to this controller'"
                >
                  {{ endpointLabel }}<span v-if="hasUnsavedEndpoint"> (unsaved)</span>
                </span>
              </div>

              <!-- Simulation Mode Indicator Badge -->
              <div v-else class="flex items-center gap-1.5">
                <span class="size-2 rounded-full bg-blue-500 dark:bg-blue-400"></span>
                <span class="font-mono text-blue-600 dark:text-blue-300 text-2xs">TwinCAT Viewport Simulation</span>
              </div>

              <div class="h-3 w-px bg-border hidden sm:block"></div>

              <!-- Live / Simulation Mode Switcher -->
              <div class="flex items-center bg-muted/40 rounded p-0.5 border border-border text-2xs">
                <button
                  type="button"
                  @click="handleSwitchToLive"
                  :class="vncMode === 'live' ? 'bg-indigo-600 text-white font-medium' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2 py-0.5 rounded transition-colors cursor-pointer"
                >
                  Live RFB
                </button>
                <button
                  type="button"
                  @click="handleSwitchToSimulation"
                  :class="vncMode === 'simulation' ? 'bg-indigo-600 text-white font-medium' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2 py-0.5 rounded transition-colors cursor-pointer"
                >
                  Simulation
                </button>
              </div>
            </div>

            <!-- Action Controls Group -->
            <div class="flex items-center gap-2">
              <!-- Send Ctrl+Alt+Del for Windows -->
              <button
                v-if="vncMode === 'live'"
                type="button"
                :disabled="connectionState !== 'connected' || !canExecuteRemote"
                @click="handleSendCtrlAltDel"
                class="px-2.5 py-1 rounded bg-muted hover:bg-muted/80 disabled:opacity-40 disabled:pointer-events-none text-foreground text-xs font-medium border border-border flex items-center gap-1 transition-colors cursor-pointer"
                title="Send Ctrl+Alt+Del to Windows Node"
              >
                <Keyboard class="w-3 h-3 text-indigo-600 dark:text-indigo-400" />
                <span class="hidden sm:inline">Ctrl+Alt+Del</span>
              </button>

              <!-- Read-only toggle -->
              <button
                type="button"
                @click="handleToggleReadOnly"
                :class="isReadOnly ? 'bg-amber-500/15 text-amber-700 dark:text-amber-300 border-amber-500/30' : 'bg-muted text-muted-foreground border-border'"
                class="px-2.5 py-1 rounded border text-xs font-medium flex items-center gap-1 transition-colors cursor-pointer"
                :title="isReadOnly ? 'Click to make session interactive' : 'Click to lock session to read-only'"
              >
                <Lock class="w-3 h-3" />
                <span>{{ isReadOnly ? 'Read-Only' : 'Interactive' }}</span>
              </button>

              <!-- Fullscreen Toggle (16:9 HD vs Windowed) -->
              <button
                type="button"
                @click="toggleFullscreen"
                :class="isFullscreen ? 'bg-indigo-500/15 text-indigo-700 dark:text-indigo-300 border-indigo-500/40' : 'bg-muted text-muted-foreground hover:text-foreground border-border'"
                class="p-1.5 rounded border transition-colors cursor-pointer"
                :title="isFullscreen ? 'Exit Fullscreen' : '16:9 HD Fullscreen Mode'"
              >
                <Minimize2 v-if="isFullscreen" class="w-3.5 h-3.5" />
                <Maximize2 v-else class="w-3.5 h-3.5" />
              </button>

              <!-- Connection Settings Toggle -->
              <button
                type="button"
                @click="showSettings = !showSettings"
                :class="showSettings ? 'bg-indigo-500/15 text-indigo-700 dark:text-indigo-300 border-indigo-500/40' : 'bg-muted text-muted-foreground hover:text-foreground border-border'"
                class="p-1.5 rounded border transition-colors cursor-pointer"
                title="Configure VNC Host & Port"
              >
                <Settings2 class="w-3.5 h-3.5" />
              </button>

              <!-- Reconnect Button -->
              <button
                type="button"
                @click="vncMode === 'live' ? connectRfb() : startLoop()"
                class="p-1.5 rounded bg-muted hover:bg-muted/80 text-muted-foreground hover:text-foreground border border-border transition-colors cursor-pointer"
                title="Reconnect / Refresh Stream"
              >
                <RefreshCw class="w-3.5 h-3.5" :class="connectionState === 'connecting' ? 'animate-spin' : ''" />
              </button>
            </div>
          </div>

          <!-- Mobile / Phone responsive touch helper bar -->
          <div class="sm:hidden px-3 py-1.5 rounded-lg bg-muted/40 border border-border text-2xs text-muted-foreground flex items-center justify-between">
            <span class="flex items-center gap-1.5 text-indigo-600 dark:text-indigo-300">
              <Smartphone class="w-3.5 h-3.5" />
              <span>Mobile Touch Optimized (Pinch to zoom / tap to click)</span>
            </span>
            <span class="font-mono text-2xs text-muted-foreground">Auto-scale</span>
          </div>

          <!-- Connection Settings Dropdown / Panel -->
          <div v-if="showSettings" class="p-3 bg-card border border-border rounded-lg space-y-2 animate-in fade-in duration-200">
            <div class="flex items-center justify-between text-xs font-semibold text-foreground border-b border-border pb-2">
              <span class="flex items-center gap-1.5">
                <Sliders class="w-3.5 h-3.5 text-indigo-600 dark:text-indigo-400" />
                VNC WebSocket Connection Parameters
              </span>
              <span class="text-2xs text-muted-foreground">
                {{ linkedEndpoint ? `Linked to ${controller.name}: ${describeVncEndpoint(linkedEndpoint, pageHostname())}` : `No endpoint linked to ${controller.name}` }}
              </span>
            </div>
            <div class="grid grid-cols-1 sm:grid-cols-4 gap-3 pt-1">
              <div>
                <label class="block text-2xs text-muted-foreground font-mono mb-1">Host / IP</label>
                <input
                  v-model="vncHost"
                  type="text"
                  placeholder="(host serving this page)"
                  class="w-full bg-background border border-input rounded px-2 py-1 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring"
                />
              </div>
              <div>
                <label class="block text-2xs text-muted-foreground font-mono mb-1">Port</label>
                <input
                  v-model.number="vncPort"
                  type="number"
                  placeholder="e.g. 6080"
                  class="w-full bg-background border border-input rounded px-2 py-1 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring"
                />
              </div>
              <div>
                <label class="block text-2xs text-muted-foreground font-mono mb-1">WebSocket Path</label>
                <input
                  v-model="vncPath"
                  type="text"
                  placeholder="websockify"
                  class="w-full bg-background border border-input rounded px-2 py-1 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring"
                />
              </div>
              <div class="flex items-end">
                <button
                  type="button"
                  @click="connectRfb(); showSettings = false"
                  class="w-full py-1 px-3 bg-indigo-600 hover:bg-indigo-500 text-white rounded text-xs font-semibold flex items-center justify-center gap-1 transition-colors cursor-pointer"
                >
                  <RefreshCw class="w-3 h-3" />
                  <span>Apply & Connect</span>
                </button>
              </div>
            </div>
            <div class="flex items-center justify-between gap-3 flex-wrap pt-1">
              <p class="text-2xs text-muted-foreground">
                The endpoint is stored on the controller. Leave the host empty when the VNC gateway is published on the host serving this page.
              </p>
              <div class="flex items-center gap-2">
                <label class="flex items-center gap-1.5 text-2xs text-muted-foreground font-mono cursor-pointer">
                  <input v-model="vncSecure" type="checkbox" class="accent-indigo-600" />
                  <span>wss://</span>
                </label>
                <RbacTooltip :disabled="!canManageEndpoints" :tooltip="RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT">
                  <button
                    type="button"
                    :disabled="!canManageEndpoints || !formEndpoint || !hasUnsavedEndpoint || isSavingLink"
                    @click="handleSaveLink"
                    class="py-1 px-3 bg-muted hover:bg-muted/80 text-foreground border border-border rounded text-xs font-medium disabled:opacity-40 disabled:pointer-events-none transition-colors cursor-pointer"
                  >
                    {{ isSavingLink ? 'Saving...' : 'Save link to controller' }}
                  </button>
                </RbacTooltip>
                <button
                  v-if="linkedEndpoint && canManageEndpoints"
                  type="button"
                  :disabled="isSavingLink"
                  @click="handleUnlink"
                  class="py-1 px-3 text-rose-600 dark:text-rose-400 hover:bg-rose-500/10 border border-rose-500/30 rounded text-xs font-medium disabled:opacity-40 transition-colors cursor-pointer"
                >
                  Unlink
                </button>
              </div>
            </div>
            <p v-if="linkError" class="text-2xs text-rose-600 dark:text-rose-400">{{ linkError }}</p>
          </div>

          <!-- Main Viewport Canvas Container -->
          <div
            ref="viewportWrapperRef"
            :class="[
              isFullscreen
                ? 'fixed inset-0 z-50 w-screen h-screen bg-black rounded-none border-none flex items-center justify-center p-0 m-0'
                : 'relative rounded-lg overflow-hidden border border-border bg-black aspect-video flex items-center justify-center'
            ]"
          >
            <!-- Fullscreen Exit Floating Button -->
            <button
              v-if="isFullscreen"
              type="button"
              @click="toggleFullscreen"
              class="absolute top-4 right-4 z-50 px-3 py-1.5 rounded-lg bg-card/90 hover:bg-card text-foreground border border-border backdrop-blur-xs transition-colors cursor-pointer shadow-xl text-xs flex items-center gap-1.5"
              title="Exit Fullscreen (Esc)"
            >
              <Minimize2 class="w-3.5 h-3.5 text-indigo-600 dark:text-indigo-400" />
              <span>Exit Fullscreen</span>
            </button>

            <!-- LIVE NO-VNC CONTAINER (RFB injects its canvas here) -->
            <div
              v-show="vncMode === 'live'"
              ref="vncContainerRef"
              class="w-full h-full flex items-center justify-center overflow-hidden [&_canvas]:max-w-full [&_canvas]:max-h-full [&_canvas]:object-contain [&_canvas]:cursor-crosshair"
            ></div>

            <!-- SIMULATION CANVAS FALLBACK -->
            <canvas
              v-show="vncMode === 'simulation'"
              ref="vncCanvasRef"
              width="800"
              height="450"
              class="w-full h-full object-contain cursor-crosshair select-none"
            ></canvas>

            <!-- Error Overlay with Action Buttons -->
            <div
              v-if="vncMode === 'live' && connectionState === 'error'"
              class="absolute inset-0 bg-background/90 flex flex-col items-center justify-center p-6 text-center space-y-4 animate-in fade-in"
            >
              <AlertCircle class="w-8 h-8 shrink-0 text-rose-600 dark:text-rose-400" />
              <div class="space-y-1 max-w-md">
                <h4 class="text-sm font-semibold text-foreground">Unable to Connect to Live VNC Stream</h4>
                <p class="text-xs text-muted-foreground">
                  {{ errorMessage || `Could not establish a WebSocket connection to ${endpointLabel}` }}
                </p>
                <p class="text-2xs text-muted-foreground mt-2">
                  Check that the remote desktop gateway linked to {{ controller.name }} is running and reachable from this browser.
                </p>
              </div>
              <div class="flex items-center gap-3 pt-2">
                <button
                  type="button"
                  @click="connectRfb"
                  class="px-4 py-2 bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-semibold rounded-lg flex items-center gap-1.5 transition-colors cursor-pointer"
                >
                  <RefreshCw class="w-3.5 h-3.5" />
                  <span>Retry Connection</span>
                </button>
                <button
                  type="button"
                  @click="handleSwitchToSimulation"
                  class="px-4 py-2 bg-muted hover:bg-muted/80 text-foreground text-xs font-medium rounded-lg border border-border flex items-center gap-1.5 transition-colors cursor-pointer"
                >
                  <Play class="w-3.5 h-3.5 text-blue-600 dark:text-blue-400" />
                  <span>Switch to Simulated Viewport</span>
                </button>
              </div>
            </div>

            <!-- No endpoint linked / link could not be resolved -->
            <div
              v-if="vncMode === 'live' && connectionState !== 'error' && connectionState !== 'connecting' && connectionState !== 'credentials' && connectionState !== 'connected' && (linkState === 'unlinked' || linkState === 'error') && !formEndpoint"
              class="absolute inset-0 bg-background/90 flex flex-col items-center justify-center p-6 text-center space-y-4 animate-in fade-in"
            >
              <Monitor class="w-8 h-8 shrink-0 text-muted-foreground" />
              <div class="space-y-1 max-w-md">
                <h4 class="text-sm font-semibold text-foreground">
                  {{ linkState === 'error' ? 'Remote access link unavailable' : `No remote desktop linked to ${controller.name}` }}
                </h4>
                <p class="text-xs text-muted-foreground">
                  {{ linkState === 'error'
                    ? linkError
                    : 'This controller has no VNC endpoint. Link its gateway (host, port, websocket path) to view its desktop here.' }}
                </p>
              </div>
              <div class="flex items-center gap-3 pt-2">
                <button
                  v-if="linkState === 'error'"
                  type="button"
                  @click="startVncSession"
                  class="px-4 py-2 bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-semibold rounded-lg flex items-center gap-1.5 transition-colors cursor-pointer"
                >
                  <RefreshCw class="w-3.5 h-3.5" />
                  <span>Retry</span>
                </button>
                <button
                  v-else
                  type="button"
                  @click="showSettings = true"
                  class="px-4 py-2 bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-semibold rounded-lg flex items-center gap-1.5 transition-colors cursor-pointer"
                >
                  <Settings2 class="w-3.5 h-3.5" />
                  <span>{{ canManageEndpoints ? 'Link endpoint' : 'Enter endpoint for this session' }}</span>
                </button>
                <button
                  type="button"
                  @click="handleSwitchToSimulation"
                  class="px-4 py-2 bg-muted hover:bg-muted/80 text-foreground text-xs font-medium rounded-lg border border-border flex items-center gap-1.5 transition-colors cursor-pointer"
                >
                  <Play class="w-3.5 h-3.5 text-blue-600 dark:text-blue-400" />
                  <span>Simulated Viewport</span>
                </button>
              </div>
            </div>

            <!-- Credentials the VNC server asks for -->
            <form
              v-if="vncMode === 'live' && connectionState === 'credentials'"
              class="absolute inset-0 bg-background/90 flex flex-col items-center justify-center p-6 text-center space-y-3 animate-in fade-in"
              data-test="vnc-credentials"
              @submit.prevent="submitCredentials"
            >
              <Lock class="w-8 h-8 shrink-0 text-muted-foreground" />
              <div class="space-y-1 max-w-md">
                <h4 class="text-sm font-semibold text-foreground">The VNC server asks for credentials</h4>
                <p class="text-xs text-muted-foreground">They go to the VNC server for this connection only; Heimdall does not store them.</p>
              </div>
              <div class="flex flex-col gap-2 w-full max-w-xs">
                <input
                  v-if="credentialTypes.includes('username')"
                  v-model="vncUsername"
                  type="text"
                  autocomplete="username"
                  placeholder="User name"
                  aria-label="VNC user name"
                  data-test="vnc-username"
                  class="w-full bg-background border border-input rounded px-2 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring"
                />
                <input
                  v-if="credentialTypes.includes('password')"
                  v-model="vncPassword"
                  type="password"
                  autocomplete="current-password"
                  placeholder="Password"
                  aria-label="VNC password"
                  data-test="vnc-password"
                  class="w-full bg-background border border-input rounded px-2 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring"
                />
                <input
                  v-if="credentialTypes.includes('target')"
                  v-model="vncTarget"
                  type="text"
                  autocomplete="off"
                  placeholder="Target"
                  aria-label="VNC target"
                  data-test="vnc-target"
                  class="w-full bg-background border border-input rounded px-2 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring"
                />
              </div>
              <div class="flex items-center gap-3 pt-1">
                <button
                  type="submit"
                  data-test="vnc-credentials-submit"
                  class="px-4 py-2 bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-semibold rounded-lg transition-colors cursor-pointer"
                >
                  Connect
                </button>
                <button
                  type="button"
                  data-test="vnc-credentials-cancel"
                  class="px-4 py-2 bg-muted hover:bg-muted/80 text-foreground text-xs font-medium rounded-lg border border-border transition-colors cursor-pointer"
                  @click="cancelCredentials"
                >
                  Cancel
                </button>
              </div>
            </form>

            <!-- Connecting Overlay -->
            <div
              v-if="vncMode === 'live' && connectionState === 'connecting'"
              class="absolute inset-0 bg-black/70 flex flex-col items-center justify-center gap-3"
            >
              <div class="size-8 rounded-full border-2 border-indigo-500 border-t-transparent animate-spin"></div>
              <span class="text-xs font-mono text-muted-foreground">Connecting to RFB 3.8 WebSocket...</span>
            </div>
          </div>
        </template>

        <!-- PROVIDER 2: DAMEWARE MRC DEEP-LINK -->
        <template v-else-if="activeProvider === 'dameware'">
          <div class="p-6 rounded-lg bg-card border border-border space-y-5">
            <div class="flex items-start gap-4">
              <Radio class="w-6 h-6 shrink-0 text-muted-foreground" />
              <div class="space-y-1">
                <h4 class="text-sm font-semibold text-foreground">DameWare Mini Remote Control (MRC) Integration</h4>
                <p class="text-xs text-muted-foreground leading-relaxed">
                  Launch an optimized, native DameWare MRC session using registered deep-link handler URI scheme (<code class="font-mono text-teal-600 dark:text-teal-300 text-2xs">dwmrc://</code>).
                  Seamlessly bypasses browser sandbox limitations with zero-install native client bridging.
                </p>
              </div>
            </div>

            <!-- Endpoint Configuration Box -->
            <div class="p-4 rounded-lg bg-muted/40 border border-border space-y-3 font-mono text-xs">
              <div class="flex items-center justify-between text-muted-foreground">
                <span>DameWare URI Scheme:</span>
                <span class="text-emerald-600 dark:text-emerald-400 font-sans text-2xs flex items-center gap-1">
                  <span class="size-1.5 rounded-full bg-emerald-500 dark:bg-emerald-400"></span> DWRCS Service Listening (Port {{ damewarePort }})
                </span>
              </div>
              <p v-if="unusableAddress" class="text-2xs font-sans text-rose-600 dark:text-rose-400" data-test="unusable-address">
                The address this controller reported ({{ unusableAddress }}) is not a plain IP address or host name, so no DameWare link is built from it.
              </p>
              <p v-else-if="!damewareUri" class="text-2xs font-sans text-muted-foreground">This controller has reported no address.</p>
              <div v-if="damewareUri" class="p-2.5 rounded bg-card border border-border text-teal-600 dark:text-teal-300 flex items-center justify-between overflow-x-auto gap-2">
                <span class="select-all truncate">{{ damewareUri }}</span>
                <button
                  type="button"
                  @click="handleCopyDamewareUri"
                  class="shrink-0 p-1.5 rounded bg-muted hover:bg-muted/80 text-foreground transition-colors flex items-center gap-1 text-2xs cursor-pointer"
                >
                  <Check v-if="isCopied" class="w-3.5 h-3.5 text-emerald-600 dark:text-emerald-400" />
                  <Copy v-else class="w-3.5 h-3.5" />
                  <span>{{ isCopied ? 'Copied' : 'Copy' }}</span>
                </button>
              </div>
            </div>

            <!-- Action buttons -->
            <div class="flex items-center gap-3 pt-2">
              <RbacButton
                :has-permission="canExecuteRemote"
                capability="canExecuteRemote"
                :disabled="!damewareUri"
                @click="handleLaunchDameware"
                class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-semibold px-4 py-2 rounded-lg flex items-center gap-2 transition-colors cursor-pointer"
              >
                <ExternalLink class="w-3.5 h-3.5" />
                <span>Launch DameWare Client</span>
              </RbacButton>

              <button
                type="button"
                :disabled="!damewareUri"
                @click="handleCopyDamewareUri"
                class="bg-muted hover:bg-muted/80 text-foreground text-xs font-medium px-3.5 py-2 rounded-lg border border-border flex items-center gap-1.5 transition-colors cursor-pointer disabled:opacity-40 disabled:pointer-events-none"
              >
                <Copy class="w-3.5 h-3.5" />
                <span>Copy Launch Link</span>
              </button>
            </div>
          </div>
        </template>

        <!-- PROVIDER 3: RDP CONNECTION -->
        <template v-else-if="activeProvider === 'rdp'">
          <div class="p-6 rounded-lg bg-card border border-border space-y-5">
            <div class="flex items-start gap-4">
              <Terminal class="w-6 h-6 shrink-0 text-muted-foreground" />
              <div class="space-y-1">
                <h4 class="text-sm font-semibold text-foreground">Microsoft Remote Desktop Protocol (RDP)</h4>
                <p class="text-xs text-muted-foreground leading-relaxed">
                  Download a pre-configured <code class="font-mono text-indigo-600 dark:text-indigo-300 text-2xs">.rdp</code> configuration file for high-performance Windows Terminal Services session with multi-monitor support.
                </p>
              </div>
            </div>

            <div class="p-4 rounded-lg bg-muted/40 border border-border space-y-2 font-mono text-xs">
              <div class="flex items-center justify-between text-muted-foreground">
                <span>RDP Host Address:</span>
                <span class="text-foreground">{{ nativeClientHost ? `${nativeClientHost.authority}:${rdpPort}` : 'no usable address' }}</span>
              </div>
              <p v-if="unusableAddress" class="text-2xs font-sans text-rose-600 dark:text-rose-400" data-test="unusable-address">
                The address this controller reported ({{ unusableAddress }}) is not a plain IP address or host name, so no .rdp file is built from it.
              </p>
              <div class="flex items-center justify-between text-muted-foreground">
                <span>Target Architecture:</span>
                <span class="text-foreground">{{ controller.osVersion || 'Windows 10 Enterprise LTSC' }}</span>
              </div>
            </div>

            <div class="flex items-center gap-3 pt-2">
              <RbacButton
                :has-permission="canExecuteRemote"
                capability="canExecuteRemote"
                :disabled="!rdpDownloadContent"
                @click="handleDownloadRdp"
                class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-semibold px-4 py-2 rounded-lg flex items-center gap-2 transition-colors cursor-pointer"
              >
                <ExternalLink class="w-3.5 h-3.5" />
                <span>Download .RDP Profile</span>
              </RbacButton>
            </div>
          </div>
        </template>
      </div>

      <!-- Dialog Footer -->
      <div class="px-6 py-3 border-t border-border bg-card flex items-center justify-between text-xs text-muted-foreground flex-wrap gap-2">
        <div class="flex items-center gap-2">
          <ShieldCheck class="w-3.5 h-3.5 text-emerald-600 dark:text-emerald-400" />
          <span>Sessions are cryptographically audited with operator token binding.</span>
        </div>
        <Button
          variant="outline"
          size="sm"
          @click="emit('update:open', false)"
          class="border-border bg-card text-muted-foreground hover:text-foreground text-xs cursor-pointer"
        >
          Close Session
        </Button>
      </div>
    </DialogContent>
  </Dialog>
</template>
