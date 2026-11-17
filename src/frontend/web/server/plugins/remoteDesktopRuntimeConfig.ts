import { shareGatewayFlag } from '../utils/remoteDesktopConfig'

/**
 * The browser learns whether to use the remote-desktop relay from the server's run-time setting, not from
 * the build: each page request's runtime config (serialized into the page) gets `remoteDesktopGateway`
 * from `HEIMDALL_REMOTE_DESKTOP_GATEWAY` (see shareGatewayFlag).
 */
export default defineNitroPlugin((nitroApp) => {
  nitroApp.hooks.hook('request', (event) => {
    shareGatewayFlag(event.path, useRuntimeConfig(event))
  })
})
