export type ControllerRole = 'Primary' | 'Secondary' | 'Safety' | 'Motion' | 'Vision' | 'Gateway' | 'Autonomous'

export type ControllerType = 
  | 'IPC' 
  | 'PLC' 
  | 'SoftPLC' 
  | 'RobotController' 
  | 'Dispenser' 
  | 'VisionController' 
  | 'AutonomousDevice'

export type HardwareCategory = 
  | 'NIC' 
  | 'CPU' 
  | 'RAM' 
  | 'Storage' 
  | 'Servo' 
  | 'FieldbusCoupler' 
  | 'DispenserHead' 
  | 'Sensor' 
  | 'Motor' 
  | 'Camera' 
  | 'Valve' 
  | 'General'

export type SoftwareType = 
  | 'OS' 
  | 'Driver' 
  | 'SoftPLC_Project' 
  | 'MES_Connector' 
  | 'OPC_UA_NodeSet' 
  | 'Patch' 
  | 'License'

export type InterconnectProtocol = 
  | 'EtherCAT' 
  | 'PROFINET' 
  | 'OPC_UA' 
  | 'ModbusTCP' 
  | 'EtherNet_IP' 
  | 'Serial' 
  | 'Ethernet'

export interface ResponsibleTeam {
  id: string
  name: string
  description?: string
}

export interface Manufacturer {
  id: string
  name: string
  website?: string
  supportContact?: string
}

export interface Supplier {
  id: string
  name: string
  website?: string
  contactPerson?: string
  email?: string
}

export interface DiskSpaceInfo {
  totalFreeGB: number
  osDriveFreeGB: number
  drives?: Record<string, number>
}

export interface BeckhoffDriverInfo {
  adapterName: string
  driverVersion: string
  serviceName: string
  pciDeviceId: string
  isRealtimeDriverBound: boolean
}

export interface ControllerTelemetry {
  cpuUsagePercent?: number
  ramUsagePercent?: number
  diskSpace?: DiskSpaceInfo
  beckhoffRT?: BeckhoffDriverInfo
  ipAddress?: string
  osVersion?: string
  lastOnline?: string
  isOnline: boolean
}

export interface StationControllerLink {
  id: string
  stationId: string
  controllerId: string
  hostname?: string
  name?: string
  ipAddress?: string
  role?: ControllerRole | string
  isPrimary?: boolean
  createdAt?: string
}

export interface ProductionStation {
  id: string
  name: string
  displayName?: string
  customIdentifier: string
  pinnedObjectHandle?: string | null
  /** Null: no organisation, a global row every organisation sees (`utils/tenantRows.realOrganizationId`). */
  organizationId?: string | null
  isOnline?: boolean
  alertCount?: number
  primaryControllerId?: string
  primaryControllerName?: string
  controllers?: StationControllerLink[]
  responsibleTeams?: ResponsibleTeam[]
  hardwareComponents?: HardwareComponent[]
  children?: BaseInventoryItem[]
}

/** Folded agent run state the backend keeps per client PC (`SystemMetadata.AgentLifecycle.State`). */
export type AgentRunState = 'online' | 'stopped' | 'offline'

/**
 * The agent's last lifecycle report (contract "heimdall.lifecycle/1"): from the controller list
 * (`systemMetadata.AgentLifecycle`) or live from the `AgentLifecycleChanged` hub event.
 */
export interface AgentLifecycleInfo {
  /** started, online, stopping, connection_lost or recovered. */
  phase?: string
  state?: AgentRunState | string | null
  level?: string
  message?: string
  at?: string
  sessionId?: string
  /** For "started": how the previous run ended (agent_crash, os_shutdown, ...). */
  previousRunClassification?: string | null
  /** For "stopping": why and on whose initiative. */
  stopReason?: string | null
  stopInitiator?: string | null
}

export interface IndustrialController {
  id: string
  name: string
  displayName?: string
  hostname: string
  macAddress: string
  ipAddress?: string
  machineIdentifier?: string
  /** Operating system reported by the agent (system metadata or software inventory). */
  osVersion?: string
  controllerType?: ControllerType
  pinnedObjectHandle?: string | null
  lastOnline?: string | null
  lastSeen?: string | null
  /** Null: no organisation, a global row every organisation sees (`utils/tenantRows.realOrganizationId`). */
  organizationId?: string | null
  controlledMachines?: Array<{ id: string; name: string; customIdentifier?: string; pinnedObjectHandle?: string }>
  machines?: Array<{ id: string; name: string; customIdentifier?: string; pinnedObjectHandle?: string }>
  responsibleTeams?: ResponsibleTeam[]
  inventoryItems?: BaseInventoryItem[]
  telemetry?: ControllerTelemetry
  freeDiskSpace?: DiskSpaceInfo
  systemMetadata?: Record<string, any>
  adOuPath?: string
  ouTags?: Record<string, any>
  agentLifecycle?: AgentLifecycleInfo
  /** Lifecycle timeline (last report of each phase, plus live reports), newest first (`utils/agentLifecycle.ts`). */
  agentLifecycleTimeline?: import('~/utils/agentLifecycle').AgentLifecycleTimelineEntry[]
  /**
   * How far the agent's clock is off the backend's, in seconds (positive: behind), from its latest live report;
   * null when the backend has none since it started (`utils/agentClock.ts`).
   */
  agentClockOffsetSeconds?: number | null
}

export interface BaseInventoryItem {
  id: string
  name: string
  displayName?: string
  itemType: string
  organizationId?: string
  costInHUF?: number
  purchaseDate?: string
  serialNumber?: string
  manufacturerId?: string
  manufacturer?: Manufacturer
  supplierId?: string
  supplier?: Supplier
  clientPcId?: string
  clientPc?: IndustrialController
  machineId?: string
  machine?: ProductionStation
  parentId?: string
  parent?: BaseInventoryItem
  children?: BaseInventoryItem[]
  responsibleTeams?: ResponsibleTeam[]
  metadata?: Record<string, any>
  topLevelFlags?: {
    type?: 'hardware' | 'software' | 'peripherals'
  }
}

export interface HardwareComponent extends BaseInventoryItem {
  revision?: string
  modelNumber?: string
  category?: HardwareCategory
  firmware?: SoftwareAsset[]
}

export interface SoftwareAsset extends BaseInventoryItem {
  version?: string
  licenseKey?: string
  softwareType?: SoftwareType
  copiaRepoUrl?: string
  copiaCommitSha?: string
}

export interface EquipmentInterconnect {
  id: string
  sourceEquipmentId: string
  sourceEquipmentName?: string
  targetEquipmentId: string
  targetEquipmentName?: string
  interconnectType: string
  protocol: InterconnectProtocol | string
  channelInfo?: string
  portOrAddress?: string
  status: 'Active' | 'Inactive' | 'Degraded'
  metadata?: Record<string, any>
}

export interface FloorPlan {
  id: string
  name: string
  svgContent: string
  anchors: Array<{
    handle: string
    name: string
    x?: number
    y?: number
  }>
  createdAt: string
}

export interface AgentEventItem {
  id?: string
  title: string
  description: string
  time: string
  source?: string
  level?: string
  severity: 'low' | 'medium' | 'high' | 'critical'
}
