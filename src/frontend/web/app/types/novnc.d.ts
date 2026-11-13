/**
 * Ambient declarations for `@novnc/novnc` (1.x), which ships plain JavaScript without types.
 * Only the RFB surface Heimdall uses is declared; extend it when more of the API is needed.
 */
declare module '@novnc/novnc' {
  /** Constructor options of the noVNC RFB client. */
  export interface RfbOptions {
    shared?: boolean
    credentials?: { username?: string; password?: string; target?: string }
    repeaterID?: string
    wsProtocols?: string[]
  }

  /** `detail` payloads of the CustomEvents an RFB instance dispatches. */
  export interface RfbEventDetailMap {
    connect: Record<string, never>
    disconnect: { clean: boolean }
    securityfailure: { status: number; reason?: string }
    desktopname: { name: string }
    credentialsrequired: { types: string[] }
    clipboard: { text: string }
    bell: Record<string, never>
  }

  export default class RFB extends EventTarget {
    constructor(target: HTMLElement, urlOrChannel: string | WebSocket, options?: RfbOptions)

    viewOnly: boolean
    focusOnClick: boolean
    clipViewport: boolean
    scaleViewport: boolean
    resizeSession: boolean
    showDotCursor: boolean
    background: string
    qualityLevel: number
    compressionLevel: number

    disconnect(): void
    sendCredentials(credentials: { username?: string; password?: string; target?: string }): void
    sendCtrlAltDel(): void
    sendKey(keysym: number, code: string | null, down?: boolean): void
    focus(options?: FocusOptions): void
    blur(): void
    clipboardPasteFrom(text: string): void

    addEventListener<K extends keyof RfbEventDetailMap>(
      type: K,
      listener: (event: CustomEvent<RfbEventDetailMap[K]>) => void,
      options?: boolean | AddEventListenerOptions
    ): void
    addEventListener(
      type: string,
      listener: EventListenerOrEventListenerObject | null,
      options?: boolean | AddEventListenerOptions
    ): void
  }
}
