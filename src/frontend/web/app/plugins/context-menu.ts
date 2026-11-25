import { vCtx } from '~/utils/contextMenuDirective'

/** Registers `v-ctx` (entity binding of the global right-click menu; it sets the `data-ctx` attribute). */
export default defineNuxtPlugin((nuxtApp) => {
  nuxtApp.vueApp.directive('ctx', vCtx)
})
