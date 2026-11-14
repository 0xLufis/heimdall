import { ref, onMounted } from 'vue'
import type { TicketAttachment } from '~/types/maintenance'
import { uploadTicketAttachment } from '~/utils/ticketAttachmentUpload'
import { toast } from 'vue-sonner'
import { fetchErrorMessage, isRequestRefused } from '~/utils/fetchError'

export interface OfflineTicketPayload {
  id?: string
  ticketNumber?: string
  stationId: string
  stationName: string
  controllerId?: string
  title: string
  description: string
  priority: 'Low' | 'Medium' | 'High' | 'Critical'
  reportedByUserId?: string
  reportedByUserName?: string
  assignedTechnicianId?: string
  assignedTechnicianName?: string
  createdAt?: string
  /** Picked files (data URLs), uploaded to the ticket once it is created. */
  attachments?: TicketAttachment[]
}

const BASE_STORAGE_KEY = 'heimdall_pending_tickets'

export function useOfflineTickets(tenantScope?: string) {
  const pendingTickets = ref<OfflineTicketPayload[]>([])
  const isSyncing = ref(false)
  const storageKey = tenantScope ? `heimdall:${tenantScope}:pending_tickets` : BASE_STORAGE_KEY

  const loadPendingTickets = () => {
    if (typeof localStorage === 'undefined') return
    try {
      const stored = localStorage.getItem(storageKey) || localStorage.getItem(BASE_STORAGE_KEY)
      if (stored) {
        pendingTickets.value = JSON.parse(stored)
      }
    } catch (e) {
      console.error('Error reading pending tickets from storage:', e)
    }
  }

  const savePendingTickets = () => {
    if (typeof localStorage === 'undefined') return
    try {
      localStorage.setItem(storageKey, JSON.stringify(pendingTickets.value))
    } catch (e) {
      console.error('Error writing pending tickets to storage:', e)
    }
  }

  const queueOfflineTicket = async (ticketData: OfflineTicketPayload) => {
    const timestamp = new Date().toISOString()
    const uuidSuffix = typeof crypto !== 'undefined' && crypto.randomUUID 
      ? crypto.randomUUID().substring(0, 8) 
      : Math.floor(Math.random() * 1000).toString()
    const payload: OfflineTicketPayload = {
      ...ticketData,
      id: `offline-${Date.now()}-${uuidSuffix}`,
      createdAt: timestamp
    }

    pendingTickets.value.push(payload)
    savePendingTickets()

    // Register Background Sync if available in browser Service Worker
    if (typeof navigator !== 'undefined' && 'serviceWorker' in navigator && 'SyncManager' in window) {
      try {
        const registration = await navigator.serviceWorker.ready
        if ((registration as any).sync) {
          await (registration as any).sync.register('sync-tickets')
        }
      } catch (err) {
        console.warn('Background Sync registration failed, will retry when back online:', err)
      }
    }

    return payload
  }

  const syncPendingTickets = async () => {
    if (pendingTickets.value.length === 0 || isSyncing.value) return
    isSyncing.value = true

    const queue = [...pendingTickets.value]
    const remaining: OfflineTicketPayload[] = []

    for (const ticket of queue) {
      try {
        const { attachments, ...fields } = ticket
        const res = await $fetch<{ success: boolean; ticket: any }>('/api/tickets', {
          method: 'POST',
          body: fields
        })

        if (!res || !res.success) {
          remaining.push(ticket)
        } else if (attachments?.length && res.ticket?.id) {
          for (const att of attachments) {
            await uploadTicketAttachment(res.ticket.id, att).catch(e => console.warn('Offline ticket attachment upload failed:', e))
          }
        }
      } catch (err) {
        if (isRequestRefused(err)) {
          // Refused for its content (unknown assignee, a machine of another organisation): retrying
          // fails the same way, so it leaves the queue and the user is told.
          toast.error(`Queued ticket "${ticket.title}" was refused: ${fetchErrorMessage(err, 'rejected by the server')}`)
          continue
        }
        console.error('Failed to sync offline ticket:', err)
        remaining.push(ticket)
      }
    }

    pendingTickets.value = remaining
    savePendingTickets()
    isSyncing.value = false
  }

  onMounted(() => {
    loadPendingTickets()
    if (typeof window !== 'undefined') {
      window.addEventListener('online', syncPendingTickets)
    }
  })

  return {
    pendingTickets,
    isSyncing,
    queueOfflineTicket,
    syncPendingTickets,
    loadPendingTickets
  }
}
