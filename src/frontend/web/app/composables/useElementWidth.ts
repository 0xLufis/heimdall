import { onMounted, onUnmounted, ref, type Ref } from 'vue'

/**
 * Pixel width of an element, kept current with a ResizeObserver. Charts draw their SVG at this
 * width so text and marks keep their real size instead of scaling with a fixed viewBox.
 */
export function useElementWidth(target: Ref<HTMLElement | null>, initial = 640): Ref<number> {
  const width = ref(initial)
  let observer: ResizeObserver | null = null
  onMounted(() => {
    const el = target.value
    if (!el) return
    if (el.clientWidth) width.value = el.clientWidth
    if (typeof ResizeObserver === 'undefined') return
    observer = new ResizeObserver((entries) => {
      const w = entries[0]?.contentRect.width
      if (w) width.value = w
    })
    observer.observe(el)
  })
  onUnmounted(() => observer?.disconnect())
  return width
}
