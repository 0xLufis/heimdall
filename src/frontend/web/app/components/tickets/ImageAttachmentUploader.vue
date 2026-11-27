<script setup lang="ts">
import { useAppI18n } from '~/composables/useAppI18n'
import { ref, computed, onMounted, onUnmounted } from 'vue'
import { Upload, X, ZoomIn, ImageOff, Paperclip } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import type { TicketAttachment } from '~/types/maintenance'
import { MAX_TICKET_ATTACHMENT_BYTES, TICKET_ATTACHMENT_IMAGE_TYPES } from '~/utils/ticketAttachmentUpload'

const props = withDefaults(
  defineProps<{
    modelValue: TicketAttachment[]
    label?: string
    maxFiles?: number
  }>(),
  {
    label: undefined,
    maxFiles: 10
  }
)

// i18n: every user-visible text goes through t()
// i18n-allow: PNG, JPEG, WebP, SVG
const { t } = useAppI18n()

const emit = defineEmits<{
  (e: 'update:modelValue', value: TicketAttachment[]): void
}>()

const isDragging = ref(false)
const lightboxOpen = ref(false)
const lightboxSrc = ref('')
const lightboxName = ref('')
const fileInputRef = ref<HTMLInputElement | null>(null)

// What the backend stores (no SVG: it can carry script); 10 MB each.
const ACCEPTED_TYPES: readonly string[] = TICKET_ATTACHMENT_IMAGE_TYPES

function generateId(): string {
  return `att_${Date.now()}_${Math.random().toString(36).slice(2, 9)}`
}

function isAtLimit(): boolean {
  return props.modelValue.length >= props.maxFiles
}

async function fileToBase64(file: File): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(reader.result as string)
    reader.onerror = reject
    reader.readAsDataURL(file)
  })
}

async function processFiles(files: FileList | File[]) {
  const arr = Array.from(files)
  const allowed = arr.filter(f => ACCEPTED_TYPES.includes(f.type) && f.size <= MAX_TICKET_ATTACHMENT_BYTES)
  const remaining = props.maxFiles - props.modelValue.length
  const toProcess = allowed.slice(0, remaining)

  const newAttachments: TicketAttachment[] = await Promise.all(
    toProcess.map(async (file) => {
      const url = await fileToBase64(file)
      return {
        id: generateId(),
        ticketId: '',
        fileName: file.name,
        contentType: file.type,
        fileSize: file.size,
        uploadedAt: new Date().toISOString(),
        url
      } satisfies TicketAttachment
    })
  )

  emit('update:modelValue', [...props.modelValue, ...newAttachments])
}

function onDragEnter(e: DragEvent) {
  e.preventDefault()
  isDragging.value = true
}

function onDragOver(e: DragEvent) {
  e.preventDefault()
}

function onDragLeave(e: DragEvent) {
  // only reset when actually leaving the drop zone element
  const target = e.currentTarget as HTMLElement
  if (!target.contains(e.relatedTarget as Node)) {
    isDragging.value = false
  }
}

function onDrop(e: DragEvent) {
  e.preventDefault()
  isDragging.value = false
  if (e.dataTransfer?.files) {
    processFiles(e.dataTransfer.files)
  }
}

function onFileInputChange(e: Event) {
  const input = e.target as HTMLInputElement
  if (input.files) processFiles(input.files)
  input.value = ''
}

function openPicker() {
  if (isAtLimit()) return
  fileInputRef.value?.click()
}

function removeAttachment(id: string) {
  emit('update:modelValue', props.modelValue.filter(a => a.id !== id))
}

function openLightbox(att: TicketAttachment) {
  lightboxSrc.value = att.url ?? ''
  lightboxName.value = att.fileName
  lightboxOpen.value = true
}

// Paste from clipboard
async function onWindowPaste(e: ClipboardEvent) {
  if (!e.clipboardData) return
  const files = Array.from(e.clipboardData.files).filter(f => ACCEPTED_TYPES.includes(f.type))
  const items = Array.from(e.clipboardData.items)
    .filter(it => ACCEPTED_TYPES.includes(it.type))
    .map(it => it.getAsFile())
    .filter(Boolean) as File[]

  const combined = files.length ? files : items
  if (combined.length) {
    e.preventDefault()
    processFiles(combined)
  }
}

onMounted(() => window.addEventListener('paste', onWindowPaste))
onUnmounted(() => window.removeEventListener('paste', onWindowPaste))

const thumbnailCount = computed(() => props.modelValue.length)
</script>

<template>
  <div class="space-y-3">
    <div v-if="label" class="flex items-center gap-2">
      <Paperclip class="w-4 h-4 text-muted-foreground" />
      <span class="text-xs font-medium text-muted-foreground">{{ label ?? t('tickets.uploader.label') }}</span>
      <span class="text-xs font-mono text-muted-foreground/60">({{ thumbnailCount }}/{{ maxFiles }})</span>
    </div>

    <!-- Drop Zone -->
    <div
      class="relative border-2 border-dashed rounded-lg p-6 text-center transition-colors duration-200 cursor-pointer"
      :class="[
        isDragging
          ? 'border-primary bg-primary/10 text-primary'
          : isAtLimit()
            ? 'border-border bg-muted/30 cursor-not-allowed opacity-50'
            : 'border-border bg-muted/30 hover:border-primary/60 hover:bg-primary/5 text-muted-foreground hover:text-foreground'
      ]"
      @dragenter="onDragEnter"
      @dragover="onDragOver"
      @dragleave="onDragLeave"
      @drop="onDrop"
      @click="openPicker"
    >
      <input
        ref="fileInputRef"
        type="file"
        multiple
        :accept="ACCEPTED_TYPES.join(',')"
        class="hidden"
        @change="onFileInputChange"
      />
      <Upload class="w-6 h-6 mx-auto mb-2 opacity-60" />
      <p class="text-xs font-semibold">
        {{ isAtLimit() ? t('tickets.uploader.limit') : t('tickets.uploader.drop') }}
      </p>
      <p class="text-2xs text-muted-foreground mt-1">PNG, JPEG, WebP, SVG</p>
    </div>

    <!-- Thumbnail Grid -->
    <div v-if="modelValue.length > 0" class="grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 gap-2">
      <div
        v-for="att in modelValue"
        :key="att.id"
        class="relative group aspect-square bg-muted rounded-lg overflow-hidden border border-border hover:border-primary/50 transition-colors"
      >
        <!-- Thumbnail -->
        <img
          v-if="att.url"
          :src="att.url"
          :alt="att.fileName"
          class="w-full h-full object-cover"
        />
        <div v-else class="w-full h-full flex items-center justify-center">
          <ImageOff class="w-6 h-6 text-muted-foreground" />
        </div>

        <!-- Overlay actions -->
        <div class="absolute inset-0 bg-background/60 opacity-0 group-hover:opacity-100 transition-opacity flex items-center justify-center gap-2">
          <button
            class="p-1.5 bg-muted hover:bg-primary text-foreground hover:text-primary-foreground rounded-lg transition-colors"
            :title="t('tickets.uploader.view')" :aria-label="t('tickets.uploader.view')"
            @click.stop="openLightbox(att)"
          >
            <ZoomIn class="w-3.5 h-3.5" />
          </button>
          <button
            class="p-1.5 bg-muted hover:bg-destructive text-foreground hover:text-destructive-foreground rounded-lg transition-colors"
            :title="t('tickets.uploader.remove')" :aria-label="t('tickets.uploader.remove')"
            @click.stop="removeAttachment(att.id)"
          >
            <X class="w-3.5 h-3.5" />
          </button>
        </div>

        <!-- File name tooltip at bottom -->
        <div class="absolute bottom-0 inset-x-0 px-1.5 py-1 bg-background/80 opacity-0 group-hover:opacity-100 transition-opacity">
          <p class="text-xs font-mono text-foreground truncate">{{ att.fileName }}</p>
        </div>
      </div>
    </div>

    <!-- Lightbox Dialog -->
    <Dialog v-model:open="lightboxOpen">
      <DialogContent :show-close="false" class="max-w-4xl bg-card border-border p-2">
        <DialogHeader class="px-4 pt-4 flex flex-row items-center justify-between">
          <DialogTitle class="text-sm font-mono text-foreground truncate">{{ lightboxName }}</DialogTitle>
          <Button
            variant="ghost"
            size="icon"
            class="h-7 w-7 text-muted-foreground hover:text-foreground rounded-lg cursor-pointer shrink-0"
            :aria-label="t('common.actions.close')"
            @click="lightboxOpen = false"
          >
            <X class="w-4 h-4" />
          </Button>
        </DialogHeader>
        <div class="flex items-center justify-center p-4 max-h-[80vh] overflow-auto">
          <img
            :src="lightboxSrc"
            :alt="lightboxName"
            class="max-w-full max-h-full object-contain rounded-lg"
          />
        </div>
      </DialogContent>
    </Dialog>
  </div>
</template>
