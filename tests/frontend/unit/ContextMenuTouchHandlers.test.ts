import { describe, it, expect, vi, beforeEach } from 'vitest'
import { useGlobalContextMenu } from '../../../src/frontend/web/app/composables/useGlobalContextMenu'

describe('Global context menu (touch)', () => {
  describe('Global Context Menu Navigation & Touch Handlers', () => {
    beforeEach(() => {
      const { closeContextMenu } = useGlobalContextMenu()
      closeContextMenu()
    })

    it('supports TouchEvent and touch coordinate extraction', () => {
      const { openContextMenu, isOpen, x, y } = useGlobalContextMenu()

      const fakeTouchEvent = {
        touches: [{ clientX: 250, clientY: 350 }],
        preventDefault: vi.fn(),
        stopPropagation: vi.fn()
      } as any

      openContextMenu(fakeTouchEvent, {
        entityType: 'machine',
        entityId: 'm-touch-01',
        entityName: 'Touch Station'
      })

      expect(isOpen.value).toBe(true)
      expect(x.value).toBe(250)
      expect(y.value).toBe(350)
      expect(fakeTouchEvent.preventDefault).toHaveBeenCalled()
    })

    it('provides bindLongPress helper for mobile/touchscreen operational panels', () => {
      vi.useFakeTimers()
      const { bindLongPress, isOpen } = useGlobalContextMenu()

      const longPress = bindLongPress({
        entityType: 'machine',
        entityId: 'm-longpress',
        entityName: 'Long Press Cell'
      }, 500)

      const fakeTouchEvent = {
        touches: [{ clientX: 180, clientY: 220 }],
        preventDefault: vi.fn(),
        stopPropagation: vi.fn()
      } as any

      longPress.onTouchstart(fakeTouchEvent)
      expect(isOpen.value).toBe(false)

      // Fast-forward past 500ms
      vi.advanceTimersByTime(500)
      expect(isOpen.value).toBe(true)

      vi.useRealTimers()
    })
  })
})
