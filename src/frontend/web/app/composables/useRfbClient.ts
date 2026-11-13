import type RFB from '@novnc/novnc'
import type { RfbOptions } from '@novnc/novnc'

/**
 * Composable / service wrapper for @novnc/novnc RFB client instantiation.
 * Isolates third-party DOM-dependent library imports for clean testing and SSR safety.
 */
export async function createRfbClient(
  target: HTMLElement,
  url: string,
  options: RfbOptions = {}
): Promise<RFB> {
  if (typeof window === 'undefined') {
    throw new Error('RFB client cannot be created on server side.')
  }
  const { default: RFB } = await import('@novnc/novnc')
  return new RFB(target, url, options)
}
