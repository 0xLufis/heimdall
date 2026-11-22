import { defineEventHandler, getQuery } from 'h3'
import { backendAuthHeaders } from '../../utils/backendProxy'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { featureFlags } from '../../utils/featureFlags'

// Sample datasets for the offline / local dev fallback.
// Compiled only into dev builds (`__HEIMDALL_DEV__`; a production `nuxi build` drops the literal) and
// served only with dev features on, when the backend has no data.
const SEED_MACHINES: any[] = __HEIMDALL_DEV__ ? [
  {
    id: 'mach-op10',
    name: 'OP10 Machining Cell',
    hostname: 'OP10-CELL-01',
    customIdentifier: 'STATION-OP10-01',
    displayName: 'Main CNC Milling Station',
    organizationId: 'Production Floor A',
    technology: 'Assembly',
    machineType: 'Milling',
    groupId: 'Line 01 - Body Assembly Alpha',
    responsibleTeams: [{ id: 'team-mech', name: 'Mechanical Maintenance' }],
    controllers: [
      { id: 'ctrl-101', name: 'Siemens S7-1500 PLC', hostname: 'plc-op10.local' }
    ],
    children: [
      {
        id: 'comp-101',
        name: 'Spindle Motor Assembly 15kW',
        serialNumber: 'SN-SPINDLE-994',
        itemType: 'hardware',
        costInHUF: 1850000,
        purchaseDate: '2023-04-12T00:00:00Z',
        manufacturer: { name: 'Siemens' },
        equipmentStatus: 'InMachine',
        storageLocation: 'OP10 Main Spindle Mount',
        technology: 'Assembly',
        isStockItem: false,
        metadata: { Power: '15kW', MaxRPM: '12000' }
      },
      {
        id: 'comp-102',
        name: 'Coolant Flow Sensor Array',
        serialNumber: 'SN-SENSOR-441',
        itemType: 'hardware',
        costInHUF: 320000,
        purchaseDate: '2024-01-15T00:00:00Z',
        manufacturer: { name: 'IFM Electronic' },
        equipmentStatus: 'InMachine',
        storageLocation: 'OP10 Feed Line',
        technology: 'Assembly',
        isStockItem: false,
        metadata: { PressureRange: '0-10Bar', Protocol: 'IO-Link' }
      }
    ],
    inventoryItems: [
      {
        id: 'soft-101',
        name: 'Sinumerik CNC Runtime v4.9',
        serialNumber: 'LIC-CNC-4921',
        itemType: 'software',
        costInHUF: 650000,
        version: '4.9.2',
        equipmentStatus: 'InMachine',
        technology: 'Assembly',
        isStockItem: false,
        metadata: { LicenseType: 'Floating', Seats: '5' }
      }
    ]
  },
  {
    id: 'mach-op20',
    name: 'OP20 Robotic Welding Station',
    hostname: 'OP20-WELD-02',
    customIdentifier: 'STATION-OP20-02',
    displayName: 'KUKA Robotic Welding Cell',
    organizationId: 'Production Floor A',
    technology: 'Welding',
    machineType: 'Soldering',
    groupId: 'Line 02 - Robotic Welding Cell',
    responsibleTeams: [{ id: 'team-elec', name: 'Electrical Engineering' }],
    controllers: [
      { id: 'ctrl-201', name: 'KUKA KRC4 Controller', hostname: 'kuka-op20.local' }
    ],
    children: [
      {
        id: 'comp-201',
        name: 'KUKA Servo Driver Module 30A',
        serialNumber: 'SN-SERVO-881',
        itemType: 'hardware',
        costInHUF: 940000,
        purchaseDate: '2023-09-01T00:00:00Z',
        manufacturer: { name: 'KUKA' },
        equipmentStatus: 'InMachine',
        storageLocation: 'OP20 Axis Drive',
        technology: 'Welding',
        isStockItem: false,
        metadata: { Voltage: '400V', Current: '30A' }
      }
    ],
    inventoryItems: []
  },
  {
    id: 'mach-op30',
    name: 'OP30 Automated Quality Inspector',
    hostname: 'OP30-INSPECT-03',
    customIdentifier: 'STATION-OP30-03',
    displayName: 'Cognex Optical Inspection Station',
    organizationId: 'Production Floor B',
    technology: 'Test',
    machineType: 'Automatic Optical Inspection',
    groupId: 'Line 09 - Optical Quality Inspection',
    responsibleTeams: [{ id: 'team-quality', name: 'Quality Automation' }],
    controllers: [],
    children: [
      {
        id: 'comp-301',
        name: 'Cognex In-Sight 9000 Camera',
        serialNumber: 'SN-CAM-9081',
        itemType: 'hardware',
        costInHUF: 2100000,
        purchaseDate: '2024-02-10T00:00:00Z',
        manufacturer: { name: 'Cognex' },
        equipmentStatus: 'InMachine',
        storageLocation: 'OP30 Camera Mount',
        technology: 'Test',
        isStockItem: false,
        metadata: { Resolution: '12MP', FPS: '60' }
      }
    ],
    inventoryItems: [
      {
        id: 'soft-301',
        name: 'VisionPro Deep Learning Suite',
        serialNumber: 'LIC-VPRO-99',
        itemType: 'software',
        costInHUF: 1450000,
        version: '3.2.0',
        equipmentStatus: 'InMachine',
        technology: 'Test',
        isStockItem: false,
        metadata: { Module: 'OCR & Defect Detection' }
      }
    ]
  }
] : []

// Compiled only into dev builds (`__HEIMDALL_DEV__`; a production `nuxi build` drops the literal) and
// served only with dev features on, when the backend has no data.
const SEED_CLIENTS: any[] = __HEIMDALL_DEV__ ? [
  {
    id: 'pc-workstation-01',
    name: 'IPC-AssemblyLine-Line1',
    hostname: 'ipc-line1.factory.local',
    customIdentifier: 'IPC-L1-01',
    displayName: 'Line 1 Master Workstation',
    organizationId: 'Production Floor A',
    lastOnline: new Date(Date.now() - 2 * 60 * 1000).toISOString(),
    responsibleTeams: [{ id: 'team-it', name: 'Industrial IT' }],
    controlledMachines: [
      { id: 'mach-op10', customIdentifier: 'STATION-OP10-01', name: 'OP10 Machining Cell' },
      { id: 'mach-op20', customIdentifier: 'STATION-OP20-02', name: 'OP20 Robotic Welding Station' }
    ],
    children: [
      {
        id: 'comp-pc-1',
        name: 'Advantech Industrial PC Chassis',
        serialNumber: 'SN-ADV-7721',
        itemType: 'hardware',
        costInHUF: 780000,
        purchaseDate: '2022-11-20T00:00:00Z',
        manufacturer: { name: 'Advantech' },
        metadata: { CPU: 'Core i7-11700E', RAM: '32GB DDR4' }
      }
    ],
    inventoryItems: [
      {
        id: 'soft-pc-1',
        name: 'Windows 10 IoT Enterprise LTSC',
        serialNumber: 'LIC-WIN-IOT-11',
        itemType: 'software',
        costInHUF: 120000,
        version: '21H2',
        metadata: { Build: '19044.2965' }
      }
    ]
  },
  {
    id: 'pc-workstation-02',
    name: 'IPC-InspectionLine-Line2',
    hostname: 'ipc-line2.factory.local',
    customIdentifier: 'IPC-L2-02',
    displayName: 'Quality Inspection HMI Node',
    organizationId: 'Production Floor B',
    lastOnline: new Date(Date.now() - 45 * 60 * 1000).toISOString(),
    responsibleTeams: [{ id: 'team-quality', name: 'Quality Automation' }],
    controlledMachines: [
      { id: 'mach-op30', customIdentifier: 'STATION-OP30-03', name: 'OP30 Automated Quality Inspector' }
    ],
    children: [
      {
        id: 'comp-pc-2',
        name: 'Beckhoff Industrial Panel PC',
        serialNumber: 'SN-BECK-3341',
        itemType: 'hardware',
        costInHUF: 1250000,
        purchaseDate: '2023-06-18T00:00:00Z',
        manufacturer: { name: 'Beckhoff' },
        metadata: { Display: '21.5-inch Touch', IP: 'IP65 Front' }
      }
    ],
    inventoryItems: []
  }
] : []

// Recursive node metric calculation helper
function computeNodeMetrics(node: any) {
  let hardwareCount = 0
  let softwareCount = 0
  let costHuf = 0

  const allItems = [...(node.children || []), ...(node.inventoryItems || [])]

  for (const item of allItems) {
    const rawType = (item.itemType || '').toLowerCase()
    if (rawType.includes('soft')) {
      softwareCount++
    } else {
      hardwareCount++
    }
    if (typeof item.costInHUF === 'number') costHuf += item.costInHUF
  }

  return {
    ...node,
    aggregatedMetrics: {
      hardwareCount,
      softwareCount,
      totalCostHuf: costHuf,
      totalChildItems: allItems.length
    }
  }
}

export default defineEventHandler(async (event) => {
  const query = getQuery(event)
  const primaryKey = (query.primaryKey as string) === 'client' ? 'client' : 'machine'
  const searchQuery = (query.query as string || '').toLowerCase().trim()
  const responsibility = (query.responsibility as string || 'all').trim()
  const sortBy = (query.sortBy as string || 'name').trim()
  const sortOrder = (query.sortOrder as string || 'asc').trim()

  let rawList: any[] = []

  const backendBase = backendBaseUrl()
  // As the caller (session bearer + session organisation), never the raw cookie jar.
  const forwardHeaders = await backendAuthHeaders(event)

  try {
    if (primaryKey === 'client') {
      const pcs = await $fetch<any[]>(`${backendBase}/api/v1/ClientPc`, {
        headers: forwardHeaders
      })
      if (pcs && Array.isArray(pcs) && pcs.length > 0) {
        rawList = pcs.map(p => {
          const isOnline = p.lastSeen ? (Date.now() - new Date(p.lastSeen).getTime() < 5 * 60 * 1000) : false
          return {
            id: p.id || p.Id,
            name: p.hostname || p.name || p.Name,
            hostname: p.hostname || p.Hostname,
            customIdentifier: p.machineIdentifier || p.customIdentifier || p.hostname,
            displayName: p.hostname || p.displayName,
            organizationId: p.organizationId || 'Production Floor',
            lastOnline: p.lastSeen || p.lastOnline,
            responsibleTeams: p.responsibleTeams || [],
            controlledMachines: p.controlledMachines || p.machines || [],
            children: (p.inventoryItems || p.children || []).map((c: any) => ({
              ...c,
              itemType: c.itemType || 'hardware',
              metadata: { ...(c.metadata || {}), HostPC: p.hostname }
            })),
            inventoryItems: [],
            telemetry: {
              cpuUsagePercent: p.resourceAverages?.cpuUsageAverage ?? (isOnline ? 15 : 0),
              ramUsagePercent: p.resourceAverages?.ramUsageAverage ?? (isOnline ? 38 : 0),
              freeDiskSpace: p.freeDiskSpace,
              isOnline,
              lastSeen: p.lastSeen || p.lastOnline
            },
            resourceAverages: p.resourceAverages,
            freeDiskSpace: p.freeDiskSpace
          }
        })
      }
    } else {
      const machines = await $fetch<any[]>(`${backendBase}/api/v1/inventory/machines`, {
        headers: forwardHeaders
      })
      if (machines && Array.isArray(machines) && machines.length > 0) {
        rawList = machines.map(m => ({
          id: m.id || m.Id,
          name: m.customIdentifier || m.name || m.Name,
          hostname: m.name || m.hostname,
          customIdentifier: m.customIdentifier || m.CustomIdentifier,
          displayName: m.displayName || m.DisplayName,
          organizationId: m.organizationId || 'Production Floor',
          responsibleTeams: m.responsibleTeams || [],
          controllers: m.controllers || [],
          children: m.children || [],
          inventoryItems: m.inventoryItems || []
        }))
      }
    }
  } catch {
    // Graceful fallback
  }

  if (rawList.length === 0) {
    rawList = primaryKey === 'client'
      ? (featureFlags.enableDevFeatures ? SEED_CLIENTS : [])
      : (featureFlags.enableDevFeatures ? SEED_MACHINES : [])
  }

  let filtered = rawList.map(computeNodeMetrics)

  // Search filtering
  if (searchQuery) {
    filtered = filtered.filter(item => {
      const name = (item.name || item.hostname || item.customIdentifier || '').toLowerCase()
      const disp = (item.displayName || '').toLowerCase()
      const org = (item.organizationId || '').toLowerCase()
      return name.includes(searchQuery) || disp.includes(searchQuery) || org.includes(searchQuery) || String(item.id).toLowerCase().includes(searchQuery)
    })
  }

  // Team responsibility filtering
  if (responsibility !== 'all') {
    filtered = filtered.filter(item =>
      item.responsibleTeams?.some((t: any) => t.id === responsibility || t.name?.toLowerCase() === responsibility.toLowerCase())
    )
  }

  // Sorting
  filtered.sort((a, b) => {
    let valA = a[sortBy] ?? a.aggregatedMetrics?.[sortBy] ?? a.name ?? ''
    let valB = b[sortBy] ?? b.aggregatedMetrics?.[sortBy] ?? b.name ?? ''

    if (typeof valA === 'string') valA = valA.toLowerCase()
    if (typeof valB === 'string') valB = valB.toLowerCase()

    if (valA < valB) return sortOrder === 'asc' ? -1 : 1
    if (valA > valB) return sortOrder === 'asc' ? 1 : -1
    return 0
  })

  // Tree aggregations summary
  const totalNodes = filtered.length
  const totalCost = filtered.reduce((acc, curr) => acc + (curr.aggregatedMetrics?.totalCostHuf || 0), 0)
  const totalHardware = filtered.reduce((acc, curr) => acc + (curr.aggregatedMetrics?.hardwareCount || 0), 0)
  const totalSoftware = filtered.reduce((acc, curr) => acc + (curr.aggregatedMetrics?.softwareCount || 0), 0)

  let pageNum = parseInt(query.page as string, 10)
  const pageSizeNum = parseInt(query.pageSize as string, 10)

  let pagedTree = filtered
  if (pageSizeNum > 0) {
    if (!pageNum || pageNum < 1) pageNum = 1
    const offset = (pageNum - 1) * pageSizeNum
    pagedTree = filtered.slice(offset, offset + pageSizeNum)
  }

  return {
    primaryKey,
    tree: pagedTree,
    totalCount: totalNodes,
    totalPages: pageSizeNum > 0 ? Math.ceil(totalNodes / pageSizeNum) : 1,
    page: pageNum || 1,
    pageSize: pageSizeNum || totalNodes,
    summary: {
      totalNodes,
      totalCost,
      totalHardware,
      totalSoftware
    }
  }
})
