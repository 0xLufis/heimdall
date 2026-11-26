<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { ChipGroup } from '~/components/ui/chip'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, shallowRef, reactive, onMounted, computed, watch, defineAsyncComponent } from 'vue'
import {
  Clock,
  UserCheck,
  GitBranch,
  X,
  Plus,
  Trash2,
  Check,
  AlertTriangle,
  RefreshCw,
  Shield,
  Users,
  Edit2,
  User,
  Search,
  CheckCircle2,
  Calendar as CalendarIcon
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import { Calendar as CalendarWidget } from '~/components/ui/calendar'
import DatePicker from '~/components/base/DatePicker.vue'
import { today, getLocalTimeZone, type DateValue } from '@internationalized/date'
import SearchableTargetCombobox, { type TargetItem } from '~/components/common/SearchableTargetCombobox.vue'
import { useAuthSession } from '~/composables/useAuthSession'
import { toast } from 'vue-sonner'
import { listItemContext } from '~/utils/contextMenuActions'
import { useFleetMachineTypes } from '~/composables/useFleetMachineTypes'
import { fetchErrorMessage } from '~/utils/fetchError'
import { absenceOf, absenceState, absenceIsOf, absenceCoversDay, absenceEndOfDay, absenceStartOfDay, calendarDayOf, type AbsenceRow, type AbsenceWriteBody } from '~/utils/absences'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { formatCalendarDate } from '~/utils/dateFormat'
import { hasPlantWideAccess, roleLabel } from '~/utils/roles'
import { isGlobalRowReadOnly, type OrganizationOwnedRow } from '~/utils/tenantRows'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { candidatePickerItems } from '~/utils/technicianCandidates'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'

withDefaults(defineProps<{
  isModal?: boolean
}>(), {
  isModal: false
})

const emit = defineEmits<{
  (e: 'close'): void
}>()

// ─── Constants ───────────────────────────────────────────────────────────────
const ABSENCE_REASONS = ['Sick', 'Emergency', 'Vacation', 'Training', 'Unplanned']

// ─── Session & Governance State ──────────────────────────────────────────────
const {
  user,
  userRole,
  dedicationTier,
  isPersonaSimulationAllowed
} = useAuthSession()
// Persona simulation is a dev / debug feature: dev builds only (`__HEIMDALL_DEV__`); a production build drops the bar.
const PersonaSimulatorBar = __HEIMDALL_DEV__
  ? defineAsyncComponent(() => import('~/components/debug/PersonaSimulatorBar.vue'))
  : null

// Rules and absences are organisation-owned; global rows (no organisation) are read-only for tenants
// (the backend answers 403), so their delete / return actions are hidden.
const platformAdmin = computed(() => hasPlantWideAccess(userRole.value))
const readOnlyRow = (row: OrganizationOwnedRow | null | undefined) => isGlobalRowReadOnly(row, platformAdmin.value)

// ─── Tab state ───────────────────────────────────────────────────────────────
type TabId = 'attendance' | 'dedication' | 'clusters'
const activeTab = ref<TabId>('attendance')

const tabs: { id: TabId; label: string; icon: any; count?: () => number }[] = [
  { id: 'attendance', label: 'Shift Attendance', icon: Clock, count: () => allTechnicians.value.length },
  { id: 'dedication', label: 'Technician Dedication', icon: UserCheck, count: () => rules.value.length },
  { id: 'clusters', label: 'Machine Group Clusters', icon: GitBranch, count: () => groups.value.length }
]

// ─────────────────────────────────────────────────────────────────────────────
// TAB 1 — Shift Attendance
// ─────────────────────────────────────────────────────────────────────────────
type AbsenceRecord = AbsenceRow
interface TeamsOooRecord {
  id: string
  displayName: string
}

const absences = ref<AbsenceRecord[]>([])
const teamsOoo = ref<TeamsOooRecord[]>([])
const attendanceLoading = ref(false)
const techSearch = ref('')

// The technician candidates of the backend (`/api/v1/technician/candidates`); empty until they load
// or when there are none. It used to start with eight invented names that stayed when the list failed.
const knownTechnicians = ref<string[]>([])
/** User id per candidate name: an absence names the absent person (and backup) by user id. */
const technicianIds = ref<Record<string, string>>({})

/** The absence that matters for a person now (current, else upcoming, else the last ended one), or null. */
function absenceOfTech(name: string): AbsenceRecord | null {
  return absenceOf(absences.value, { id: technicianIds.value[name], name })
}

/** Absent only while an absence is current (the backend's rule): an ended or future absence does not count. */
function technicianStatus(name: string): 'Available' | 'Absent' | 'Teams OOO' {
  const absence = absenceOfTech(name)
  if (absence && absenceState(absence) === 'current') return 'Absent'
  if (teamsOoo.value.some(t => t.displayName === name)) return 'Teams OOO'
  return 'Available'
}

/** The absence note of a row: reason and last day, and whether it is still to come or over. */
function absenceNote(absence: AbsenceRecord): string {
  const reason = absence.reason || 'Absent'
  const state = absenceState(absence)
  // Calendar days in the viewer's zone: the backend answers UTC instants.
  if (state === 'upcoming') return `${reason} (from ${calendarDayOf(absence.startDate) || '—'} until ${calendarDayOf(absence.endDate) || '—'})`
  if (state === 'ended' || state === 'inactive') return `${reason} (ended ${calendarDayOf(absence.endDate) || '—'})`
  return `${reason} (until ${calendarDayOf(absence.endDate) || '—'})`
}

const absenceFormTarget = ref<string | null>(null)
/** The absence being edited; null while recording a new one. */
const editingAbsence = ref<AbsenceRecord | null>(null)
const absenceForm = reactive({ reason: '', startDate: '', endDate: '', backupTechnician: '', backupTechnicianId: '' })
const absenceSubmitting = ref(false)
const absenceError = ref<string | null>(null)
/** The earliest day the date pickers offer: today (an absence cannot start or end in the past). */
const earliestAbsenceDay = today(getLocalTimeZone())
/** A current absence started in the past: its first day is shown, not changed (the picker cannot offer it). */
const absenceStartLocked = computed(() => !!editingAbsence.value && absenceState(editingAbsence.value) === 'current')

function openAbsenceForm(name: string, absence: AbsenceRecord | null = null) {
  absenceFormTarget.value = name
  editingAbsence.value = absence
  absenceForm.reason = absence?.reason || ''
  absenceForm.startDate = absence ? calendarDayOf(absence.startDate) : earliestAbsenceDay.toString()
  absenceForm.endDate = absence ? calendarDayOf(absence.endDate) : ''
  absenceForm.backupTechnician = absence?.backupTechnicianName || ''
  absenceForm.backupTechnicianId = absence?.backupTechnicianId || ''
  absenceError.value = null
}

function closeAbsenceForm() {
  absenceFormTarget.value = null
  editingAbsence.value = null
}

/** A picked backup carries its user id; a typed name only resolves through the candidate list. */
function onBackupPicked(item: { id?: string, isCustom?: boolean }) {
  absenceForm.backupTechnicianId = item && !item.isCustom && item.id ? item.id : ''
}

async function submitAbsence() {
  const endDate = absenceEndOfDay(absenceForm.endDate)
  if (!absenceForm.reason || !endDate || !absenceForm.startDate) {
    absenceError.value = 'Reason, first day and last day of absence are required.'
    return
  }
  if (absenceForm.endDate < absenceForm.startDate) {
    absenceError.value = 'The last day of absence cannot be before the first day.'
    return
  }
  const name = absenceFormTarget.value
  const technicianId = editingAbsence.value?.technicianId || (name ? technicianIds.value[name] : undefined)
  if (!technicianId) {
    absenceError.value = 'This person is not a user of your organisation; an absence can only be recorded for one.'
    return
  }
  const backupName = absenceForm.backupTechnician.trim()
  const backupId = backupName ? (absenceForm.backupTechnicianId || technicianIds.value[backupName]) : ''
  if (backupName && !backupId) {
    absenceError.value = `${backupName} is not a user of your organisation; pick the backup from the list.`
    return
  }
  absenceSubmitting.value = true
  absenceError.value = null
  const editing = editingAbsence.value
  // ShiftAbsenceWriteDto. The backend records the caller as `markedBy` and decides who may mark whom absent.
  const body: AbsenceWriteBody = {
    technicianId,
    technicianName: name || undefined,
    reason: absenceForm.reason,
    // A current absence keeps its stored start; otherwise the picked first day (today: from now on).
    ...(absenceStartLocked.value && editing?.startDate ? { startDate: editing.startDate } : { startDate: absenceStartOfDay(absenceForm.startDate) ?? undefined }),
    endDate,
    ...(backupId ? { backupTechnicianId: backupId, backupTechnicianName: backupName } : {}),
    active: true
  }
  try {
    await apiV1(editing ? `Technician/absences/${encodeURIComponent(editing.id)}` : 'Technician/absences', {
      method: editing ? 'PUT' : 'POST',
      body
    })
    toast.success(editing ? `Absence of ${name} saved.` : `${name} is recorded absent.`)
    closeAbsenceForm()
    await loadAttendanceData()
  } catch (caught) {
    // The server's reason: not a user of the organisation (400), not allowed to mark this person (403), ...
    absenceError.value = fetchErrorMessage(caught, 'The absence could not be saved.')
  } finally {
    absenceSubmitting.value = false
  }
}

/** Ends a current absence now (the person is back): the same absence with today's time as its end. */
async function endAbsenceNow(absence: AbsenceRecord) {
  if (!absence.technicianId || !absence.endDate) return
  const body: AbsenceWriteBody = {
    technicianId: absence.technicianId,
    technicianName: absence.technicianName || undefined,
    reason: absence.reason || 'Unplanned',
    ...(absence.startDate ? { startDate: absence.startDate } : {}),
    endDate: new Date().toISOString(),
    ...(absence.backupTechnicianId ? { backupTechnicianId: absence.backupTechnicianId, backupTechnicianName: absence.backupTechnicianName || undefined } : {}),
    active: absence.active !== false
  }
  try {
    await apiV1(`Technician/absences/${encodeURIComponent(absence.id)}`, { method: 'PUT', body })
    toast.success(`${absence.technicianName || 'The person'} is back at work.`)
    await loadAttendanceData()
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The absence could not be ended.'))
  }
}

/** The absence waiting for the removal confirmation. */
const absencePendingRemoval = ref<AbsenceRecord | null>(null)
const absenceRemoving = ref(false)

/** Deletes an absence (a mistaken, ended or future one), after the confirmation. */
async function removeAbsence(absence: AbsenceRecord) {
  absenceRemoving.value = true
  try {
    await apiV1(`Technician/absences/${encodeURIComponent(absence.id)}`, { method: 'DELETE' })
    toast.success(`Absence of ${absence.technicianName || 'the person'} removed.`)
    absencePendingRemoval.value = null
    await loadAttendanceData()
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The absence could not be removed.'))
  } finally {
    absenceRemoving.value = false
  }
}

const oooToggles = reactive<Record<string, boolean>>({})

async function toggleTeamsOoo(name: string) {
  try {
    await $fetch('/api/integrations/teams/ooo', {
      method: 'POST',
      body: { userId: name, displayName: name, isOutOfOffice: !oooToggles[name] }
    })
    oooToggles[name] = !oooToggles[name]
    await loadAttendanceData()
  } catch (err) {
    console.error('Teams OOO toggle failed', err)
  }
}

async function loadAttendanceData() {
  attendanceLoading.value = true
  try {
    const [absData, oooData, candData] = await Promise.all([
      apiV1<AbsenceRecord[]>('Technician/absences').catch(() => []),
      $fetch<any>('/api/integrations/teams/ooo').catch(() => []),
      apiV1<Array<{ id?: string, name?: string }>>('Technician/candidates').catch((): Array<{ id?: string, name?: string }> => [])
    ])
    absences.value = Array.isArray(absData) ? absData : []
    const statusList = Array.isArray(oooData) ? oooData : (oooData?.statuses ?? [])
    teamsOoo.value = statusList
    for (const t of statusList) {
      if (t && (t.displayName || t.userId)) {
        const key = t.displayName || t.userId
        oooToggles[key] = !!t.isOutOfOffice
      }
    }
    const candidates = Array.isArray(candData) ? candData : []
    const names = candidates.map(c => c.name).filter((n): n is string => Boolean(n))
    knownTechnicians.value = [...new Set(names)]
    technicianIds.value = Object.fromEntries(candidates.filter(c => c.id && c.name).map(c => [c.name!, c.id!]))
  } finally {
    attendanceLoading.value = false
  }
}

const allTechnicians = computed(() => {
  const extra = absences.value
    .map(a => a.technicianName)
    .filter((n): n is string => !!n && !knownTechnicians.value.includes(n))
  return [...new Set([...knownTechnicians.value, ...extra])]
})

const filteredTechnicians = computed(() => {
  if (!techSearch.value.trim()) return allTechnicians.value
  const q = techSearch.value.toLowerCase().trim()
  return allTechnicians.value.filter(n => n.toLowerCase().includes(q))
})

const availableCount = computed(() => {
  return allTechnicians.value.filter(n => technicianStatus(n) === 'Available').length
})

const absentCount = computed(() => {
  return allTechnicians.value.filter(n => technicianStatus(n) === 'Absent').length
})

const oooCount = computed(() => {
  return allTechnicians.value.filter(n => technicianStatus(n) === 'Teams OOO').length
})

// Roster days and absence end dates are calendar dates; the backend may send them as `yyyy-MM-dd` or as a
// midnight timestamp, both read the same (`formatCalendarDate`).
function formatDisplayDate(dateStr?: string): string {
  return formatCalendarDate(dateStr)
}

const attendanceViewMode = ref<'table' | 'calendar'>('table')
// shallowRef: DateValue classes have private fields that a deep ref would strip from the type.
const selectedCalendarDate = shallowRef<DateValue>(today(getLocalTimeZone()))

const selectedDateString = computed(() => {
  return selectedCalendarDate.value ? selectedCalendarDate.value.toString() : ''
})

const techniciansOnSelectedDate = computed(() => {
  const dateStr = selectedDateString.value
  return allTechnicians.value.map((tech) => {
    const own = absences.value.filter(a => absenceIsOf(a, { id: technicianIds.value[tech], name: tech }))
    const abs = own.find(a => absenceCoversDay(a, dateStr)) ?? null
    const isAbsent = !!abs
    const isOoo = !!oooToggles[tech]
    const status: 'Available' | 'Absent' | 'Teams OOO' = isAbsent ? 'Absent' : (isOoo ? 'Teams OOO' : 'Available')
    return {
      name: tech,
      status,
      absence: abs
    }
  })
})

// ─────────────────────────────────────────────────────────────────────────────
// TAB 2 — Technician Dedication
// ─────────────────────────────────────────────────────────────────────────────
interface DedicationRule {
  id: string
  scopeType: 'Technology' | 'Line/Group' | 'Machine' | 'technology' | 'group' | 'machine'
  target: string
  targetId?: string
  categoryFilter?: string
  technicianName: string
  technicianEmail?: string
  backupTechnician?: string
  backupTechnicianName?: string
  role?: string
  assignedByRole?: string
  assignedByUserName?: string
  /** Owning organisation; null = global (platform-owned). */
  organizationId?: string | null
}

const rules = ref<DedicationRule[]>([])
const rulesLoading = ref(false)
const showAddRule = ref(false)
const ruleSubmitting = ref(false)
const ruleError = ref<string | null>(null)
const ruleScopeFilter = ref<string>('all')

const ruleForm = reactive({
  scopeType: 'Technology' as 'Technology' | 'Line/Group' | 'Machine',
  target: '',
  categoryFilter: '',
  technicianName: '',
  /** User id of the dedicated person (the backend's `TechnicianId`): picked from the candidates, or the caller. */
  technicianId: '',
  technicianEmail: '',
  backupTechnician: '',
  role: 'Group Leader' as 'Shift Leader' | 'Group Leader' | 'Manager' | 'Engineer' | 'Technician'
})

watch([() => user.value, dedicationTier], () => {
  if (dedicationTier.value === 'self') {
    ruleForm.technicianName = user.value?.name || ''
    ruleForm.technicianId = user.value?.id || ''
    ruleForm.technicianEmail = user.value?.email || ''
    ruleForm.role = userRole.value === 'technician' ? 'Technician' : 'Engineer'
  } else if (dedicationTier.value === 'shift') {
    if (ruleForm.scopeType === 'Technology') {
      ruleForm.scopeType = 'Machine'
    }
    ruleForm.role = 'Shift Leader'
  } else if (dedicationTier.value === 'group') {
    ruleForm.role = 'Group Leader'
  } else {
    ruleForm.role = 'Manager'
  }
}, { immediate: true })

function openAddRule() {
  ruleError.value = null
  showAddRule.value = true

  if (dedicationTier.value === 'self') {
    ruleForm.technicianName = user.value?.name || ''
    ruleForm.technicianId = user.value?.id || ''
    ruleForm.technicianEmail = user.value?.email || ''
    ruleForm.role = userRole.value === 'technician' ? 'Technician' : 'Engineer'
    ruleForm.target = ''
    ruleForm.categoryFilter = ''
    ruleForm.backupTechnician = ''
  } else if (dedicationTier.value === 'shift') {
    ruleForm.scopeType = 'Machine'
    ruleForm.technicianName = ''
    ruleForm.technicianId = ''
    ruleForm.technicianEmail = ''
    ruleForm.role = 'Shift Leader'
    ruleForm.target = ''
    ruleForm.categoryFilter = ''
    ruleForm.backupTechnician = ''
  } else {
    ruleForm.technicianName = ''
    ruleForm.technicianId = ''
    ruleForm.technicianEmail = ''
    ruleForm.role = dedicationTier.value === 'group' ? 'Group Leader' : 'Manager'
    ruleForm.target = ''
    ruleForm.categoryFilter = ''
    ruleForm.backupTechnician = ''
  }
}

async function queryTechnicians(_q: string): Promise<TargetItem[]> {
  try {
    let url = 'Technician/candidates'
    if (dedicationTier.value === 'shift') {
      url += '?role=technician'
    } else if (dedicationTier.value === 'group') {
      url += '?role=engineer_technician'
    }
    return candidatePickerItems(await apiV1<unknown>(url)).map(c => ({
      ...c,
      badgeColor: c.role === 'manager'
        ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-400'
        : c.role === 'group_leader'
          ? 'border-border bg-muted text-muted-foreground'
          : c.role === 'shift_leader'
            ? 'border-cyan-500/30 bg-cyan-500/10 text-cyan-400'
            : 'border-indigo-500/30 bg-indigo-500/10 text-indigo-400'
    }))
  } catch {
    return []
  }
}

async function queryBackupTechnicians(_q: string): Promise<TargetItem[]> {
  try {
    return candidatePickerItems(await apiV1<unknown>('Technician/candidates'))
  } catch {
    return []
  }
}

const technologyOptions = computed<TargetItem[]>(() => {
  return fleetMachineTypes.value.map(mt => ({
    id: mt,
    label: mt,
    sublabel: 'Machine type in the fleet',
    category: 'Technology',
    badge: 'Tech'
  }))
})

async function queryScopeTargets(_q: string): Promise<TargetItem[]> {
  if (ruleForm.scopeType === 'Technology') {
    return technologyOptions.value
  }

  if (ruleForm.scopeType === 'Line/Group') {
    try {
      const grps = await $fetch<any[]>('/api/machine-groups').catch(() => [])
      if (grps && grps.length > 0) {
        return grps.map(g => ({
          id: g.id,
          label: g.name,
          sublabel: g.description || `Machine Types: ${(g.machineTypes || []).join(', ')}`,
          category: 'Group / Line',
          badge: g.parentId ? 'Sub-Cell' : 'Line',
          badgeColor: 'border-cyan-500/30 bg-cyan-500/10 text-cyan-400',
          raw: g
        }))
      }
    } catch (err) {
      console.warn('[DelegationsManager] machine groups unavailable:', err)
    }
    // No groups (or none loaded): no suggestions; a typed target can still be used.
    return []
  }

  try {
    const stns = await apiV1<any[]>('Machine').catch(() => [])
    if (stns && stns.length > 0) {
      return stns.map(s => ({
        id: s.customIdentifier || s.name || s.id,
        label: s.displayName || s.name || s.customIdentifier,
        sublabel: `${s.organizationId || 'Floor'} • ${s.machineType || 'Machining'}`,
        badge: s.machineType || 'Station',
        raw: s
      }))
    }
  } catch (err) {
    console.warn('[DelegationsManager] stations unavailable:', err)
  }
  return []
}

async function saveRule() {
  if (!ruleForm.target || !ruleForm.technicianName) {
    ruleError.value = 'Target and technician name are required.'
    return
  }
  // The backend dedicates a user by id; a free-text name names nobody.
  if (!ruleForm.technicianId) {
    ruleError.value = 'Pick the technician from the list.'
    return
  }
  ruleSubmitting.value = true
  ruleError.value = null
  try {
    // The backend checks who may dedicate whom (DedicationGovernance) from the session, never from the body.
    await apiV1('Technician/rules', {
      method: 'POST',
      body: {
        name: `${ruleForm.target} -> ${ruleForm.technicianName}`,
        scopeType: ruleForm.scopeType,
        targetId: ruleForm.target,
        categoryFilter: ruleForm.categoryFilter || undefined,
        technicianId: ruleForm.technicianId,
        technicianName: ruleForm.technicianName,
        technicianEmail: ruleForm.technicianEmail || undefined,
        backupTechnicianName: ruleForm.backupTechnician || undefined
      }
    })
    showAddRule.value = false
    await loadRules()
  } catch (caught) {
    ruleError.value = fetchErrorMessage(caught, 'Failed to save rule.')
  } finally {
    ruleSubmitting.value = false
  }
}

async function deleteRule(rule: DedicationRule) {
  try {
    await apiV1(`Technician/rules/${encodeURIComponent(rule.id)}`, { method: 'DELETE' })
    await loadRules()
  } catch (err) {
    // 403 for a global rule (platform-owned), 404 when it is gone.
    toast.error(fetchErrorMessage(err, 'The rule could not be deleted.'))
  }
}

/** Right-click menu of a delegation rule row. */
function ruleContext(rule: DedicationRule) {
  return listItemContext('Delegation rule', { id: rule.id, name: `${rule.target} -> ${rule.technicianName}` },
    readOnlyRow(rule) ? [] : [{ id: 'delete', label: 'Delete Rule', icon: 'delete', danger: true, run: () => deleteRule(rule) }])
}

/** Right-click menu of a technician row (attendance). */
function technicianContext(name: string) {
  const commands: Parameters<typeof listItemContext>[2] = []
  // Someone absent now is not recorded absent twice (the row offers Edit / Return to Work instead).
  if (technicianStatus(name) !== 'Absent') commands.push({ id: 'absence', label: 'Record Absence', icon: 'add', run: () => openAbsenceForm(name) })
  commands.push({ id: 'teams-ooo', label: 'Toggle Teams Out-of-Office', icon: 'toggle', run: () => toggleTeamsOoo(name) })
  return listItemContext('Technician', { id: name, name }, commands)
}

async function loadRules() {
  rulesLoading.value = true
  try {
    const data = await apiV1<DedicationRule[]>('Technician/rules').catch(() => [])
    rules.value = data ?? []
  } finally { rulesLoading.value = false }
}

const filteredRules = computed(() => {
  if (ruleScopeFilter.value === 'all') return rules.value
  return rules.value.filter(r => r.scopeType.toLowerCase() === ruleScopeFilter.value.toLowerCase())
})

// ─────────────────────────────────────────────────────────────────────────────
// TAB 3 — Machine Group Clusters
// ─────────────────────────────────────────────────────────────────────────────
interface MachineGroupItem {
  id: string
  name: string
  description?: string
  parentGroupId?: string
  parentId?: string | null
  machineTypes: string[]
  leadEngineer?: string
  leadEngineerName?: string
}

const groups = ref<MachineGroupItem[]>([])
const groupsLoading = ref(false)
const editingGroupId = ref<string | null>(null)
const showCreateGroup = ref(false)
const groupSubmitting = ref(false)
const groupError = ref<string | null>(null)

const editForm = reactive<{
  name: string
  description: string
  parentGroupId: string
  machineTypes: string[]
  leadEngineer: string
}>({
  name: '',
  description: '',
  parentGroupId: '',
  machineTypes: [],
  leadEngineer: ''
})

const createForm = reactive<{
  name: string; description: string; parentGroupId: string; machineTypes: string[]
}>({ name: '', description: '', parentGroupId: '', machineTypes: [] })

function openEditGroup(group: MachineGroupItem) {
  if (editingGroupId.value === group.id) {
    closeEditGroup()
    return
  }
  showCreateGroup.value = false
  editingGroupId.value = group.id
  editForm.name = group.name || ''
  editForm.description = group.description || ''
  editForm.parentGroupId = group.parentGroupId || group.parentId || ''
  editForm.machineTypes = [...(group.machineTypes ?? [])]
  editForm.leadEngineer = group.leadEngineer || group.leadEngineerName || ''
  groupError.value = null
}

function closeEditGroup() {
  editingGroupId.value = null
  groupError.value = null
}

function toggleEditMachineType(mt: string) {
  const idx = editForm.machineTypes.indexOf(mt)
  if (idx >= 0) editForm.machineTypes.splice(idx, 1)
  else editForm.machineTypes.push(mt)
}

function toggleCreateMachineType(mt: string) {
  const idx = createForm.machineTypes.indexOf(mt)
  if (idx >= 0) createForm.machineTypes.splice(idx, 1)
  else createForm.machineTypes.push(mt)
}

async function saveGroupCluster(groupId: string) {
  if (!editForm.name.trim()) {
    groupError.value = 'Cluster name is required.'
    return
  }
  groupSubmitting.value = true
  groupError.value = null
  try {
    await $fetch(`/api/machine-groups/${groupId}`, {
      method: 'PATCH',
      body: {
        name: editForm.name.trim(),
        description: editForm.description || undefined,
        parentId: editForm.parentGroupId || null,
        parentGroupId: editForm.parentGroupId || undefined,
        machineTypes: editForm.machineTypes,
        leadEngineer: editForm.leadEngineer || undefined,
        leadEngineerName: editForm.leadEngineer || undefined
      }
    })
    closeEditGroup()
    await loadGroups()
  } catch (caught) {
    const err = asFetchError(caught)
    groupError.value = err?.data?.message || 'Failed to save cluster.'
  } finally {
    groupSubmitting.value = false
  }
}

/** Right-click menu of a machine-group cluster card. */
function groupClusterContext(group: MachineGroupItem) {
  return listItemContext('Machine group', { id: group.id, name: group.name }, [
    { id: 'edit', label: editingGroupId.value === group.id ? 'Cancel Editing' : 'Edit Cluster', icon: 'edit', run: () => openEditGroup(group) }
  ])
}

async function deleteGroupCluster(groupId: string) {
  groupSubmitting.value = true
  groupError.value = null
  try {
    await apiV1(`machinegroup/${encodeURIComponent(groupId)}`, { method: 'DELETE' })
    closeEditGroup()
    await loadGroups()
    toast.success('Machine group cluster deleted')
  } catch (caught) {
    const msg = fetchErrorMessage(caught, 'Failed to delete cluster.')
    groupError.value = msg
    toast.error(msg)
  } finally {
    groupSubmitting.value = false
  }
}

function openCreateGroup() {
  Object.assign(createForm, { name: '', description: '', parentGroupId: '', machineTypes: [] })
  editingGroupId.value = null
  groupError.value = null
  showCreateGroup.value = true
}

async function createGroup() {
  if (!createForm.name.trim()) { groupError.value = 'Group name is required.'; return }
  groupSubmitting.value = true
  groupError.value = null
  try {
    await $fetch('/api/machine-groups', {
      method: 'POST',
      body: {
        name: createForm.name.trim(),
        description: createForm.description || undefined,
        parentGroupId: createForm.parentGroupId || undefined,
        machineTypes: createForm.machineTypes
      }
    })
    showCreateGroup.value = false
    await loadGroups()
  } catch (caught) {
    const err = asFetchError(caught)
    groupError.value = err?.data?.message || 'Failed to create group.'
  } finally { groupSubmitting.value = false }
}

async function loadGroups() {
  groupsLoading.value = true
  try {
    const data = await $fetch<MachineGroupItem[]>('/api/machine-groups').catch(() => [])
    groups.value = data ?? []
  } finally { groupsLoading.value = false }
}

// Machine types come from the fleet (and the types groups and Technology rules already use), not a fixed list.
const { machineTypes: fleetMachineTypes, load: loadFleetMachineTypes } = useFleetMachineTypes(() => [
  ...rules.value.filter(r => r.scopeType.toLowerCase() === 'technology').map(r => r.target),
  ...editForm.machineTypes,
  ...createForm.machineTypes
])

// ─── Lifecycle ───────────────────────────────────────────────────────────────
// Skeleton stats and tab body in the server render and until the first load settles (the roster
// starts from a seeded name list, so there is no "has data" shortcut); the refresh buttons keep content.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()

onMounted(async () => {
  await trackInitialLoad(Promise.all([loadAttendanceData(), loadRules(), loadGroups(), loadFleetMachineTypes()]))
})

// ─── Style helpers ───────────────────────────────────────────────────────────
const statusColor: Record<string, string> = {
  'Available': 'border-emerald-500/30 text-emerald-700 dark:text-emerald-400 bg-emerald-500/10',
  'Absent': 'border-rose-500/30 text-rose-700 dark:text-rose-400 bg-rose-500/10',
  'Teams OOO': 'border-amber-500/30 text-amber-800 dark:text-amber-400 bg-amber-500/10'
}

const scopeColor: Record<string, string> = {
  'Technology': 'text-indigo-700 dark:text-indigo-400 bg-indigo-500/10 border-indigo-500/30',
  'technology': 'text-indigo-700 dark:text-indigo-400 bg-indigo-500/10 border-indigo-500/30',
  'Line/Group': 'text-cyan-700 dark:text-cyan-400 bg-cyan-500/10 border-cyan-500/30',
  'group': 'text-cyan-700 dark:text-cyan-400 bg-cyan-500/10 border-cyan-500/30',
  'Machine': 'text-muted-foreground bg-muted border-border',
  'machine': 'text-muted-foreground bg-muted border-border'
}
</script>

<template>
  <div class="space-y-4">
    <!-- Top Hero & Stats (Page Mode) -->
    <SkeletonStatTiles v-if="!isModal && showSkeleton" layout="compact" grid-class="grid-cols-2 sm:grid-cols-4 gap-3" />
    <div v-else-if="!isModal" class="grid grid-cols-2 sm:grid-cols-4 gap-3">
      <div class="p-3.5 rounded-lg bg-card border border-border flex items-center gap-3">
        <Users class="h-5 w-5 shrink-0 text-muted-foreground" />
        <div>
          <div class="text-xs font-medium text-muted-foreground">Total Technicians</div>
          <div class="text-lg font-semibold text-foreground">{{ allTechnicians.length }}</div>
        </div>
      </div>

      <div class="p-3.5 rounded-lg bg-card border border-border flex items-center gap-3">
        <CheckCircle2 class="h-5 w-5 shrink-0 text-emerald-600 dark:text-emerald-400" />
        <div>
          <div class="text-xs font-medium text-muted-foreground">Available On Duty</div>
          <div class="text-lg font-semibold text-emerald-600 dark:text-emerald-400">{{ availableCount }}</div>
        </div>
      </div>

      <div class="p-3.5 rounded-lg bg-card border border-border flex items-center gap-3">
        <Clock class="h-5 w-5 shrink-0 text-rose-600 dark:text-rose-400" />
        <div>
          <div class="text-xs font-medium text-muted-foreground">Absences Marked</div>
          <div class="text-lg font-semibold text-rose-600 dark:text-rose-400">{{ absentCount }}</div>
        </div>
      </div>

      <div class="p-3.5 rounded-lg bg-card border border-border flex items-center gap-3">
        <UserCheck class="h-5 w-5 shrink-0 text-amber-600 dark:text-amber-400" />
        <div>
          <div class="text-xs font-medium text-muted-foreground">Teams OOO Status</div>
          <div class="text-lg font-semibold text-amber-600 dark:text-amber-400">{{ oooCount }}</div>
        </div>
      </div>
    </div>

    <!-- Main Card Container -->
    <div class="bg-card border border-border rounded-lg overflow-hidden flex flex-col text-foreground">
      <!-- Card Header -->
      <div class="p-6 border-b border-border bg-card/95">
        <div class="flex items-center justify-between">
          <div class="flex items-center gap-3">
            <Shield class="h-6 w-6 shrink-0 text-muted-foreground" />
            <div>
              <h3 class="text-lg font-semibold tracking-tight text-foreground flex flex-wrap items-center gap-2">
                <span>Preferred Technicians & Governance</span>
                <Badge variant="outline" class="shrink-0 text-xs font-bold border-indigo-500/40 text-indigo-700 dark:text-indigo-300 bg-indigo-500/10">
                  Multi-Tier Role Access
                </Badge>
              </h3>
              <p class="text-2xs font-bold text-muted-foreground mt-0.5">
                Shift Attendance · Dedication Rules · Machine Group Clusters
              </p>
            </div>
          </div>
          <Button v-if="isModal" variant="ghost" size="icon" @click="emit('close')" class="text-muted-foreground hover:text-foreground rounded-lg">
            <X class="h-5 w-5" />
          </Button>
        </div>

        <!-- Role Simulator Bar (switch the test role live to check governance; dev / debug feature, dev builds only) -->
        <PersonaSimulatorBar v-if="PersonaSimulatorBar && isPersonaSimulationAllowed" />

        <!-- Tab row -->
        <div class="flex gap-1 mt-4 p-1 bg-muted/50 rounded-lg border border-border w-fit">
          <button
            v-for="tab in tabs"
            :key="tab.id"
            @click="activeTab = tab.id"
            :class="['flex items-center gap-2 px-4 py-2 rounded-lg text-xs font-semibold transition-colors', activeTab === tab.id ? 'bg-card text-foreground border border-border' : 'text-muted-foreground hover:text-foreground hover:bg-muted/60']"
          >
            <component :is="tab.icon" class="h-3.5 w-3.5" />
            <span>{{ tab.label }}</span>
            <span v-if="tab.count" class="ml-1 text-2xs font-mono px-1.5 py-0.2 bg-muted rounded-full text-muted-foreground">
              {{ tab.count() }}
            </span>
          </button>
        </div>
      </div>

      <!-- Tab body -->
      <div class="p-6 space-y-4">
        <!-- ══════════════════════════════════════════════════════════════ -->
        <!-- TAB 1: Shift Attendance                                       -->
        <!-- ══════════════════════════════════════════════════════════════ -->
        <SkeletonTable v-if="showSkeleton" :columns="6" :rows="6" data-testid="delegations-skeleton" />
        <div v-else-if="activeTab === 'attendance'" class="space-y-4">
          <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
            <div class="relative w-full sm:w-72">
              <Search class="w-3.5 h-3.5 absolute left-3 top-1/2 -translate-y-1/2 text-muted-foreground" />
              <Input
                v-model="techSearch"
                placeholder="Search technicians..."
                class="pl-8 h-8 bg-background border-border text-foreground text-xs rounded-lg"
              />
            </div>

            <div class="flex items-center gap-2">
              <div class="flex items-center p-0.5 bg-muted/60 rounded-lg border border-border">
                <button
                  type="button"
                  @click="attendanceViewMode = 'table'"
                  class="px-3 py-1 rounded-lg text-xs font-bold transition-colors"
                  :class="attendanceViewMode === 'table' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                >
                  Table
                </button>
                <button
                  type="button"
                  @click="attendanceViewMode = 'calendar'"
                  class="px-3 py-1 rounded-lg text-xs font-bold transition-colors flex items-center gap-1.5"
                  :class="attendanceViewMode === 'calendar' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                >
                  <CalendarIcon class="w-3.5 h-3.5" />
                  Calendar
                </button>
              </div>

              <Button variant="ghost" size="sm" @click="loadAttendanceData" :disabled="attendanceLoading"
                      class="h-8 text-muted-foreground hover:text-foreground text-xs font-bold rounded-lg border border-border bg-background">
                <RefreshCw class="h-3.5 w-3.5 mr-1.5" :class="attendanceLoading && 'animate-spin'" />
                Refresh Attendance
              </Button>
            </div>
          </div>

          <!-- Calendar View -->
          <div v-if="attendanceViewMode === 'calendar'" class="grid grid-cols-1 lg:grid-cols-12 gap-4">
            <div class="lg:col-span-5 p-4 rounded-lg bg-card border border-border flex flex-col items-center justify-center">
              <div class="w-full flex items-center justify-between pb-3 mb-2 border-b border-border">
                <span class="text-xs font-semibold text-foreground flex items-center gap-2">
                  <CalendarIcon class="w-4 h-4 text-muted-foreground" />
                  <span>Shift Attendance Calendar</span>
                </span>
                <Badge variant="outline" class="text-xs font-mono border-border text-foreground bg-muted">
                  {{ selectedDateString }}
                </Badge>
              </div>
              <CalendarWidget
                v-model="selectedCalendarDate"
                class="rounded-lg border border-border/70 bg-background/50"
              />
            </div>

            <div class="lg:col-span-7 p-5 rounded-lg bg-card border border-border flex flex-col justify-between space-y-4">
              <div>
                <div class="flex items-center justify-between pb-3 border-b border-border">
                  <div>
                    <h4 class="text-sm font-bold text-foreground">
                      Roster for {{ formatDisplayDate(selectedDateString) }}
                    </h4>
                    <p class="text-xs text-muted-foreground">Status and coverage on the selected date</p>
                  </div>
                  <Badge variant="outline" class="text-xs font-bold border-border">
                    {{ techniciansOnSelectedDate.filter(t => t.status === 'Available').length }} Available
                  </Badge>
                </div>

                <div class="divide-y divide-border/60 max-h-[300px] overflow-y-auto mt-2">
                  <div
                    v-for="tech in techniciansOnSelectedDate"
                    :key="tech.name"
                    class="py-2.5 flex items-center justify-between gap-3 text-xs"
                  >
                    <div class="flex items-center gap-2">
                      <div class="w-6 h-6 rounded-full bg-muted border border-border flex items-center justify-center font-bold text-xs">
                        {{ tech.name.split(' ').map(n => n[0]).join('').slice(0, 2) }}
                      </div>
                      <span class="font-bold text-foreground">{{ tech.name }}</span>
                    </div>

                    <div class="flex items-center gap-2">
                      <Badge variant="outline" class="text-xs font-bold" :class="statusColor[tech.status]">
                        {{ tech.status }}
                      </Badge>

                      <Button
                        v-if="tech.status !== 'Absent'"
                        size="sm"
                        variant="ghost"
                        class="h-6 text-2xs px-2 text-muted-foreground hover:text-foreground"
                        @click="openAbsenceForm(tech.name)"
                      >
                        Mark Absent
                      </Button>
                      <Button
                        v-else-if="tech.absence && !readOnlyRow(tech.absence)"
                        size="sm"
                        variant="ghost"
                        class="h-6 text-xs px-2 font-bold"
                        @click="openAbsenceForm(tech.name, tech.absence)"
                      >
                        Edit
                      </Button>
                    </div>
                  </div>
                </div>
              </div>

              <div class="p-3 bg-muted/30 rounded-lg border border-border text-2xs text-muted-foreground flex items-center justify-between">
                <span>Absences on this date: <strong class="text-rose-600 dark:text-rose-400 font-bold">{{ techniciansOnSelectedDate.filter(t => t.status === 'Absent').length }}</strong></span>
                <span>Teams OOO: <strong class="text-amber-600 dark:text-amber-400 font-bold">{{ techniciansOnSelectedDate.filter(t => t.status === 'Teams OOO').length }}</strong></span>
              </div>
            </div>
          </div>

          <!-- Technicians Grid / Table (Table View) -->
          <div v-if="attendanceViewMode === 'table'" class="rounded-lg border border-border overflow-hidden bg-card">
            <table class="w-full text-left text-xs">
              <thead class="bg-muted/40 border-b border-border text-muted-foreground text-2xs font-semibold">
                <tr>
                  <th class="py-3 px-4">Technician</th>
                  <th class="py-3 px-4">Status</th>
                  <th class="py-3 px-4">Absence Notes</th>
                  <th class="py-3 px-4">Backup Support</th>
                  <th class="py-3 px-4 text-center">Teams Sync</th>
                  <th class="py-3 px-4 text-right">Actions</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border/60">
                <tr v-for="tech in filteredTechnicians" :key="tech" v-ctx="technicianContext(tech)" class="hover:bg-muted/30 transition-colors">
                  <td class="py-3 px-4 font-bold text-foreground flex items-center gap-2">
                    <div class="w-7 h-7 rounded-full bg-muted border border-border flex items-center justify-center text-foreground font-bold text-xs">
                      {{ tech.split(' ').map(n => n[0]).join('').slice(0, 2) }}
                    </div>
                    <span>{{ tech }}</span>
                  </td>
                  <td class="py-3 px-4">
                    <Badge variant="outline" class="text-xs font-bold" :class="statusColor[technicianStatus(tech)]">
                      {{ technicianStatus(tech) }}
                    </Badge>
                  </td>
                  <td class="py-3 px-4 text-muted-foreground">
                    <span v-if="absenceOfTech(tech)" data-testid="absence-note">
                      {{ absenceNote(absenceOfTech(tech)!) }}
                    </span>
                    <span v-else class="text-muted-foreground font-mono text-2xs">—</span>
                  </td>
                  <td class="py-3 px-4 text-muted-foreground">
                    <span v-if="technicianStatus(tech) === 'Absent' && absenceOfTech(tech)?.backupTechnicianName" class="text-indigo-600 dark:text-indigo-400 font-semibold">
                      {{ absenceOfTech(tech)?.backupTechnicianName }}
                    </span>
                    <span v-else class="text-muted-foreground font-mono text-2xs">—</span>
                  </td>
                  <td class="py-3 px-4 text-center">
                    <button
                      type="button"
                      class="px-2 py-0.5 rounded text-xs font-bold border transition-colors"
                      :class="oooToggles[tech] ? 'bg-amber-500/20 text-amber-800 dark:text-amber-300 border-amber-500/40' : 'bg-background text-muted-foreground border-border hover:text-foreground'"
                      @click="toggleTeamsOoo(tech)"
                    >
                      {{ oooToggles[tech] ? 'Teams OOO' : 'In Office' }}
                    </button>
                  </td>
                  <td class="py-3 px-4 text-right">
                    <div class="flex items-center justify-end gap-1.5">
                      <template v-if="absenceOfTech(tech) && !readOnlyRow(absenceOfTech(tech))">
                        <Button
                          v-if="technicianStatus(tech) === 'Absent'"
                          size="sm"
                          variant="ghost"
                          class="h-7 text-xs text-emerald-600 dark:text-emerald-400 hover:text-emerald-500 hover:bg-emerald-500/10 font-bold"
                          data-testid="absence-end"
                          @click="endAbsenceNow(absenceOfTech(tech)!)"
                        >
                          Return to Work
                        </Button>
                        <Button
                          v-if="['current', 'upcoming'].includes(absenceState(absenceOfTech(tech)!))"
                          size="sm"
                          variant="ghost"
                          class="h-7 text-xs"
                          data-testid="absence-edit"
                          @click="openAbsenceForm(tech, absenceOfTech(tech))"
                        >
                          Edit
                        </Button>
                        <Button
                          size="sm"
                          variant="ghost"
                          class="h-7 text-xs text-muted-foreground hover:text-destructive"
                          data-testid="absence-remove"
                          :aria-label="`Remove the absence of ${tech}`"
                          @click="absencePendingRemoval = absenceOfTech(tech)"
                        >
                          Remove
                        </Button>
                      </template>
                      <span
                        v-if="absenceOfTech(tech) && readOnlyRow(absenceOfTech(tech))"
                        class="text-2xs text-muted-foreground"
                        data-testid="absence-shared"
                        title="This absence has no organisation (a shared record): only a platform administrator can change or remove it."
                      >Shared record, read-only</span>
                      <Button
                        v-if="technicianStatus(tech) !== 'Absent' && absenceState(absenceOfTech(tech) ?? { active: false }) !== 'upcoming'"
                        size="sm"
                        variant="outline"
                        class="h-7 text-xs border-border text-foreground hover:bg-muted rounded-lg"
                        data-testid="absence-mark"
                        @click="openAbsenceForm(tech)"
                      >
                        Mark Absent
                      </Button>
                    </div>
                  </td>
                </tr>
                <tr v-if="filteredTechnicians.length === 0" data-testid="technicians-empty">
                  <td colspan="6" class="py-6 px-4 text-center text-xs text-muted-foreground">
                    {{ techSearch.trim() ? 'No technician matches the search.' : 'No technicians found.' }}
                  </td>
                </tr>
              </tbody>
            </table>
          </div>

          <!-- Absence form: a dialog, so it opens in view and takes the focus (r10: an inline panel below the table) -->
          <Dialog :open="!!absenceFormTarget" @update:open="(open: boolean) => { if (!open) closeAbsenceForm() }">
            <DialogContent class="sm:max-w-lg" data-testid="absence-dialog">
              <DialogHeader>
                <DialogTitle>{{ editingAbsence ? 'Edit absence' : 'Mark absence' }}: {{ absenceFormTarget }}</DialogTitle>
                <DialogDescription>The person counts as absent from the first through the last day; tickets go to the backup meanwhile.</DialogDescription>
              </DialogHeader>

              <div v-if="absenceError" data-testid="absence-error" class="p-2.5 rounded-lg bg-rose-500/10 border border-rose-500/30 text-rose-700 dark:text-rose-400 text-xs flex items-center gap-2">
                <AlertTriangle class="w-4 h-4 shrink-0" />
                <span>{{ absenceError }}</span>
              </div>

              <div class="space-y-3">
                <div>
                  <label class="text-2xs font-semibold text-muted-foreground block mb-1">Reason</label>
                  <ChipGroup
                    v-model="absenceForm.reason"
                    aria-label="Reason"
                    :options="ABSENCE_REASONS.map(r => ({ value: r, label: r }))"
                    deselectable
                    empty-value=""
                  />
                </div>

                <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
                  <div data-testid="absence-start">
                    <label class="text-2xs font-semibold text-muted-foreground block mb-1">First day absent</label>
                    <DatePicker
                      v-model="absenceForm.startDate"
                      :min-value="earliestAbsenceDay"
                      :disabled="absenceStartLocked"
                      placeholder="Select the first day"
                    />
                    <p v-if="absenceStartLocked" class="text-2xs text-muted-foreground mt-1">The absence has started; its first day stays.</p>
                  </div>
                  <div data-testid="absence-end-date">
                    <label class="text-2xs font-semibold text-muted-foreground block mb-1">Last day absent</label>
                    <DatePicker
                      v-model="absenceForm.endDate"
                      :min-value="earliestAbsenceDay"
                      placeholder="Select the last day"
                    />
                  </div>
                </div>

                <div>
                  <label class="text-2xs font-semibold text-muted-foreground block mb-1">Designated Backup</label>
                  <SearchableTargetCombobox
                    v-model="absenceForm.backupTechnician"
                    placeholder="Search a colleague of your organisation..."
                    category-label="Backup Support"
                    :allow-custom="false"
                    :query-fn="queryBackupTechnicians"
                    @select="onBackupPicked"
                    @clear="absenceForm.backupTechnicianId = ''"
                  />
                </div>
              </div>

              <DialogFooter class="gap-2">
                <Button size="sm" variant="outline" @click="closeAbsenceForm">Cancel</Button>
                <Button size="sm" :disabled="absenceSubmitting" data-testid="absence-submit" @click="submitAbsence">
                  {{ editingAbsence ? 'Save absence' : 'Record absence' }}
                </Button>
              </DialogFooter>
            </DialogContent>
          </Dialog>

          <ConfirmActionDialog
            :open="!!absencePendingRemoval"
            :title="`Remove the absence of ${absencePendingRemoval?.technicianName ?? ''}?`"
            :description="absencePendingRemoval ? `${absenceNote(absencePendingRemoval)}. The absence is deleted; this cannot be undone.` : ''"
            confirm-label="Remove absence"
            :busy="absenceRemoving"
            @update:open="(open: boolean) => { if (!open) absencePendingRemoval = null }"
            @confirm="absencePendingRemoval && removeAbsence(absencePendingRemoval)"
          />
        </div>

        <!-- ══════════════════════════════════════════════════════════════ -->
        <!-- TAB 2: Technician Dedication                                  -->
        <!-- ══════════════════════════════════════════════════════════════ -->
        <div v-else-if="activeTab === 'dedication'" class="space-y-4">
          <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
            <div class="flex items-center gap-2">
              <Button
                v-for="sc in ['all', 'technology', 'group', 'machine']"
                :key="sc"
                size="sm"
                variant="ghost"
                class="h-8 text-xs font-bold capitalize rounded-lg"
                :class="ruleScopeFilter === sc ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:bg-muted'"
                @click="ruleScopeFilter = sc"
              >
                {{ sc === 'all' ? 'All Scopes' : sc }}
              </Button>
            </div>

            <Button size="sm" class="h-8 bg-indigo-600 hover:bg-indigo-500 text-white font-bold text-xs gap-1.5 rounded-lg" @click="openAddRule">
              <Plus class="w-3.5 h-3.5" />
              Add Dedication Rule
            </Button>
          </div>

          <!-- Add Rule Form -->
          <div v-if="showAddRule" class="p-5 rounded-lg bg-card border border-indigo-500/30 space-y-4">
            <div class="flex items-center justify-between pb-3 border-b border-border">
              <div class="text-xs font-semibold text-indigo-600 dark:text-indigo-400 flex items-center gap-2">
                <UserCheck class="w-4 h-4" />
                <span>Add Dedicated Technician Rule</span>
              </div>
              <Button variant="ghost" size="sm" class="h-6 w-6 p-0 text-muted-foreground hover:text-foreground" @click="showAddRule = false">
                <X class="w-4 h-4" />
              </Button>
            </div>

            <div v-if="ruleError" class="p-3 bg-rose-500/10 border border-rose-500/30 rounded-lg text-rose-700 dark:text-rose-400 text-xs flex items-center gap-2">
              <AlertTriangle class="w-4 h-4" />
              <span>{{ ruleError }}</span>
            </div>

            <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3">
              <div>
                <label class="text-2xs font-semibold text-muted-foreground block mb-1">Scope</label>
                <SegmentedControl
                  v-model="ruleForm.scopeType"
                  aria-label="Scope"
                  :options="[{ value: 'Technology', label: 'Technology' }, { value: 'Line/Group', label: 'Line / group' }, { value: 'Machine', label: 'Machine' }]"
                  block
                />
              </div>

              <div>
                <label class="text-2xs font-semibold text-muted-foreground block mb-1">Target</label>
                <SearchableTargetCombobox
                  v-model="ruleForm.target"
                  placeholder="Select target..."
                  category-label="Target"
                  :query-fn="queryScopeTargets"
                />
              </div>

              <div>
                <label class="text-2xs font-semibold text-muted-foreground block mb-1">Technician</label>
                <SearchableTargetCombobox
                  v-model="ruleForm.technicianName"
                  placeholder="Select technician..."
                  category-label="Technicians"
                  :query-fn="queryTechnicians"
                  @select="item => { ruleForm.technicianId = 'isCustom' in item ? '' : item.id }"
                  @clear="ruleForm.technicianId = ''"
                />
              </div>

              <div>
                <label class="text-2xs font-semibold text-muted-foreground block mb-1">Backup Support</label>
                <SearchableTargetCombobox
                  v-model="ruleForm.backupTechnician"
                  placeholder="Select backup..."
                  category-label="Backup"
                  :query-fn="queryBackupTechnicians"
                />
              </div>
            </div>

            <div class="flex items-center justify-end gap-2 pt-2">
              <Button size="sm" variant="ghost" class="text-xs text-muted-foreground hover:text-foreground" @click="showAddRule = false">Cancel</Button>
              <Button size="sm" class="text-xs bg-indigo-600 hover:bg-indigo-500 text-white font-bold" :disabled="ruleSubmitting" @click="saveRule">
                Save Rule
              </Button>
            </div>
          </div>

          <!-- Rules Table -->
          <div class="rounded-lg border border-border overflow-hidden bg-card">
            <table class="w-full text-left text-xs">
              <thead class="bg-muted/40 border-b border-border text-muted-foreground text-2xs font-semibold">
                <tr>
                  <th class="py-3 px-4">Scope</th>
                  <th class="py-3 px-4">Target</th>
                  <th class="py-3 px-4">Dedicated Tech</th>
                  <th class="py-3 px-4">Backup Tech</th>
                  <th class="py-3 px-4">Assigned Authority</th>
                  <th class="py-3 px-4 text-right">Action</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border/60">
                <tr v-if="filteredRules.length === 0">
                  <td colspan="6" class="py-10 text-center text-muted-foreground text-xs">
                    No dedication rules found for this scope.
                  </td>
                </tr>
                <tr v-for="rule in filteredRules" :key="rule.id" v-ctx="ruleContext(rule)" class="hover:bg-muted/30 transition-colors">
                  <td class="py-3 px-4">
                    <Badge variant="outline" class="text-xs font-bold" :class="scopeColor[rule.scopeType]">
                      {{ rule.scopeType }}
                    </Badge>
                  </td>
                  <td class="py-3 px-4 font-bold text-foreground">
                    {{ rule.target }}
                  </td>
                  <td class="py-3 px-4 text-indigo-600 dark:text-indigo-400 font-semibold">
                    {{ rule.technicianName }}
                  </td>
                  <td class="py-3 px-4 text-muted-foreground">
                    {{ rule.backupTechnician || rule.backupTechnicianName || '—' }}
                  </td>
                  <td class="py-3 px-4">
                    <Badge variant="outline" class="text-xs font-semibold border-border text-foreground bg-muted">
                      {{ rule.assignedByRole || rule.role ? roleLabel(rule.assignedByRole || rule.role) : 'System' }}
                    </Badge>
                  </td>
                  <td class="py-3 px-4 text-right">
                    <Badge
                      v-if="readOnlyRow(rule)"
                      variant="outline"
                      class="text-2xs font-bold text-muted-foreground"
                      title="A global rule: only platform administrators change it"
                      data-testid="global-rule-badge"
                    >
                      Global
                    </Badge>
                    <Button v-else variant="ghost" size="icon" @click="deleteRule(rule)" class="h-7 w-7 text-muted-foreground hover:text-rose-600 rounded-lg">
                      <Trash2 class="w-3.5 h-3.5" />
                    </Button>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </div>

        <!-- ══════════════════════════════════════════════════════════════ -->
        <!-- TAB 3: Machine Group Clusters                                 -->
        <!-- ══════════════════════════════════════════════════════════════ -->
        <div v-else-if="activeTab === 'clusters'" class="space-y-4">
          <div class="flex items-center justify-between pb-2 border-b border-border">
            <div>
              <div class="text-xs font-semibold text-foreground">Factory Envelope Clusters</div>
              <p class="text-xs text-muted-foreground">Cluster machine types and assign dedicated engineering leadership.</p>
            </div>
            <Button size="sm" class="h-8 bg-cyan-600 hover:bg-cyan-500 text-white font-bold text-xs gap-1.5 rounded-lg" @click="openCreateGroup">
              <Plus class="w-3.5 h-3.5" />
              Create Group
            </Button>
          </div>

          <!-- Create Group Form -->
          <div v-if="showCreateGroup" class="p-5 rounded-lg bg-card border border-cyan-500/30 space-y-4">
            <h4 class="text-xs font-semibold uppercase tracking-wide text-cyan-600 dark:text-cyan-400">Create Machine Group Cluster</h4>
            <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <div>
                <label class="text-2xs font-semibold text-muted-foreground block mb-1">Name</label>
                <Input v-model="createForm.name" placeholder="e.g. SMT Line 01" class="h-9 bg-background border-border text-foreground text-xs rounded-lg" />
              </div>
              <div>
                <label class="text-2xs font-semibold text-muted-foreground block mb-1">Parent</label>
                <SearchableSelect
                  v-model="createForm.parentGroupId"
                  aria-label="Parent"
                  :options="groups.map(g => ({ id: g.id, label: g.name }))"
                  placeholder="None (Top-Level Plant)"
                  clearable
                  empty-value=""
                />
              </div>
            </div>

            <div>
              <label class="text-2xs font-semibold text-muted-foreground block mb-2">Machine Types</label>
              <p v-if="fleetMachineTypes.length === 0" class="text-2xs text-muted-foreground">No machine types in the fleet yet.</p>
              <div class="grid grid-cols-2 sm:grid-cols-4 gap-2">
                <button
                  v-for="mt in fleetMachineTypes"
                  :key="mt"
                  type="button"
                  @click="toggleCreateMachineType(mt)"
                  class="p-2 rounded-lg text-left text-xs border transition-colors flex items-center gap-1.5"
                  :class="createForm.machineTypes.includes(mt) ? 'bg-cyan-500/20 text-cyan-700 dark:text-cyan-300 border-cyan-500/40 font-bold' : 'bg-background text-muted-foreground border-border'"
                >
                  <Check v-if="createForm.machineTypes.includes(mt)" class="w-3.5 h-3.5" />
                  <span class="truncate">{{ mt }}</span>
                </button>
              </div>
            </div>

            <div class="flex justify-end gap-2 pt-2">
              <Button size="sm" variant="ghost" class="text-xs text-muted-foreground hover:text-foreground" @click="showCreateGroup = false">Cancel</Button>
              <Button size="sm" class="text-xs bg-cyan-600 hover:bg-cyan-500 text-white font-bold" :disabled="groupSubmitting" @click="createGroup">
                Save Cluster
              </Button>
            </div>
          </div>

          <!-- Groups Grid -->
          <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
            <div
              v-for="group in groups"
              :key="group.id"
              v-ctx="groupClusterContext(group)"
              class="p-4 rounded-lg bg-card border transition-colors space-y-3"
              :class="editingGroupId === group.id ? 'border-cyan-500/60 ring-1 ring-cyan-500/30' : 'border-border'"
            >
              <div class="flex items-center justify-between">
                <div class="flex items-center gap-2.5">
                  <GitBranch class="w-4 h-4 text-cyan-600 dark:text-cyan-400 shrink-0" />
                  <div>
                    <span class="font-bold text-sm text-foreground">{{ group.name }}</span>
                    <span v-if="group.parentGroupId || group.parentId" class="block text-2xs text-muted-foreground">
                      Parent: {{ groups.find(g => g.id === (group.parentGroupId || group.parentId))?.name || (group.parentGroupId || group.parentId) }}
                    </span>
                  </div>
                </div>
                <Button
                  size="sm"
                  variant="outline"
                  class="h-7 text-xs border-border text-foreground hover:bg-muted"
                  :class="editingGroupId === group.id ? 'bg-muted border-cyan-500/40 text-cyan-700 dark:text-cyan-300 font-bold' : ''"
                  @click="openEditGroup(group)"
                >
                  <Edit2 v-if="editingGroupId !== group.id" class="w-3 h-3 mr-1" />
                  {{ editingGroupId === group.id ? 'Cancel' : 'Edit' }}
                </Button>
              </div>

              <!-- View mode details -->
              <template v-if="editingGroupId !== group.id">
                <p v-if="group.description" class="text-xs text-muted-foreground">
                  {{ group.description }}
                </p>

                <div v-if="group.leadEngineer || group.leadEngineerName" class="text-xs text-muted-foreground flex items-center gap-1.5">
                  <User class="w-3.5 h-3.5 text-cyan-600 dark:text-cyan-400" />
                  <span>Lead: <span class="font-bold text-foreground">{{ group.leadEngineer || group.leadEngineerName }}</span></span>
                </div>

                <div class="flex flex-wrap gap-1.5 pt-1">
                  <span
                    v-for="mt in group.machineTypes"
                    :key="mt"
                    class="text-2xs font-mono px-2 py-0.5 rounded bg-muted border border-border text-muted-foreground"
                  >
                    {{ mt }}
                  </span>
                  <span v-if="!group.machineTypes?.length" class="text-2xs text-muted-foreground italic">
                    No machine types assigned
                  </span>
                </div>
              </template>

              <!-- Edit mode inline form -->
              <div v-else class="border-t border-border/80 pt-3 space-y-3">
                <div v-if="groupError" class="p-2.5 rounded-lg bg-rose-500/10 border border-rose-500/30 text-rose-700 dark:text-rose-400 text-xs flex items-center gap-2">
                  <AlertTriangle class="w-4 h-4 shrink-0" />
                  <span>{{ groupError }}</span>
                </div>

                <div class="grid grid-cols-1 sm:grid-cols-2 gap-2.5">
                  <div>
                    <label class="text-2xs font-semibold text-muted-foreground block mb-1">Cluster Name</label>
                    <Input
                      v-model="editForm.name"
                      placeholder="e.g. SMT Line 01"
                      class="h-8 bg-background border-border text-foreground text-xs rounded-lg"
                    />
                  </div>
                  <div>
                    <label class="text-2xs font-semibold text-muted-foreground block mb-1">Parent Cluster</label>
                    <SearchableSelect
                      v-model="editForm.parentGroupId"
                      aria-label="Parent Cluster"
                      :options="(groups.filter(item => item.id !== group.id)).map(g => ({ id: g.id, label: g.name }))"
                      placeholder="None (Top-Level Plant)"
                      clearable
                      empty-value=""
                      size="sm"
                    />
                  </div>
                </div>

                <div>
                  <label class="text-2xs font-semibold text-muted-foreground block mb-1">Lead Engineer</label>
                  <SearchableTargetCombobox
                    v-model="editForm.leadEngineer"
                    placeholder="Search candidate engineer or enter name..."
                    category-label="Lead Engineers"
                    :query-fn="queryBackupTechnicians"
                  />
                </div>

                <div>
                  <label class="text-2xs font-semibold text-muted-foreground block mb-1.5">Machine Types</label>
                  <p v-if="fleetMachineTypes.length === 0" class="text-2xs text-muted-foreground">No machine types in the fleet yet.</p>
                  <div class="grid grid-cols-2 sm:grid-cols-3 gap-1.5">
                    <button
                      v-for="mt in fleetMachineTypes"
                      :key="mt"
                      type="button"
                      @click="toggleEditMachineType(mt)"
                      class="p-1.5 rounded-lg text-left text-xs border transition-colors flex items-center gap-1.5"
                      :class="editForm.machineTypes.includes(mt) ? 'bg-cyan-500/20 text-cyan-700 dark:text-cyan-300 border-cyan-500/40 font-bold' : 'bg-background text-muted-foreground border-border hover:text-foreground'"
                    >
                      <Check v-if="editForm.machineTypes.includes(mt)" class="w-3.5 h-3.5 shrink-0" />
                      <span class="truncate">{{ mt }}</span>
                    </button>
                  </div>
                </div>

                <div class="flex items-center justify-between pt-2">
                  <Button
                    size="sm"
                    variant="ghost"
                    class="h-7 text-xs text-rose-600 hover:text-rose-500 hover:bg-rose-500/10 px-2"
                    :disabled="groupSubmitting"
                    @click="deleteGroupCluster(group.id)"
                  >
                    <Trash2 class="w-3.5 h-3.5 mr-1" />
                    Delete
                  </Button>
                  <div class="flex items-center gap-2">
                    <Button
                      size="sm"
                      variant="ghost"
                      class="h-7 text-xs text-muted-foreground hover:text-foreground"
                      @click="closeEditGroup"
                    >
                      Cancel
                    </Button>
                    <Button
                      size="sm"
                      class="h-7 text-xs bg-cyan-600 hover:bg-cyan-500 text-white font-bold"
                      :disabled="groupSubmitting"
                      @click="saveGroupCluster(group.id)"
                    >
                      <span v-if="groupSubmitting">Saving...</span>
                      <span v-else>Save Changes</span>
                    </Button>
                  </div>
                </div>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
