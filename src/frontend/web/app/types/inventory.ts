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
  phoneNumber?: string
  leadTimeDays?: number
  address?: string
  notes?: string
}

export interface KnownTag {
  id: string
  key: string
  value: string
  category?: string
  usageCount: number
  createdAt?: string
}

export interface InventoryItemTag {
  id: string
  itemId: string
  tagId: string
  tagKey: string
  tagValue: string
  createdAt?: string
}

export interface ComponentTopLevelFlags {
  type?: 'controlling' | 'sensor' | 'vision' | 'screwing' | 'coating' | 'dispensing'
  owner?: 'in-house' | 'outsourced' | 'mixed'
  customFlags?: Record<string, any>
}

export interface InventoryComponent {
  id: string
  name: string
  displayName?: string
  quantity: number
  entityCreator?: string
  entityUpdater?: string
  costCenter?: string
  costCenterOU?: string
  technology?: string
  topLevelFlags?: ComponentTopLevelFlags
  data?: any
  manufacturerId?: string
  manufacturer?: Manufacturer
  supplierId?: string
  supplier?: Supplier
  parentId?: string
  parent?: InventoryComponent
  children: InventoryComponent[]
  lateralLinkId?: string
  lateralLink?: InventoryComponent
  machineId?: string
  clientPcId?: string
}

export interface SubMachineSummary {
  id: string
  name: string
  displayName?: string
  customIdentifier: string
  subMachineIndex?: number
  cellType?: string
  machineType?: string
  status?: string
  spoc?: string
  owner?: string
  preferredTechnicianName?: string
}

export interface Machine {
  id: string
  name?: string
  displayName?: string
  organizationId?: string
  customIdentifier: string
  machineType?: string
  groupId?: string
  status?: string
  pinnedObjectHandle?: string
  clientPcs: any[]
  components: InventoryComponent[]
  // SPOC & Owner Governance
  spoc?: string
  spocUserId?: string
  owner?: string
  ownerUserId?: string
  // Industrial Hierarchy: BU > Project > Line > Sub-Line > Machine
  businessUnitGroupId?: string
  businessUnitGroupName?: string
  projectGroupId?: string
  projectGroupName?: string
  lineGroupId?: string
  lineGroupName?: string
  subLineGroupId?: string
  subLineGroupName?: string
  // Sub-Machine Architecture
  parentMachineId?: string
  parentMachineName?: string
  subMachineIndex?: number
  cellType?: 'Standard' | 'MultiMachineCell' | 'Roundtable' | string
  isSubMachine?: boolean
  isCellOrRoundtable?: boolean
  subMachines?: SubMachineSummary[]
}

// --------------------------------------------------------------------------
// Split Parts Inventory & Asset Types (docs/TODO/inventory.TODO.md)
// --------------------------------------------------------------------------

export type PartTrackingType = 'bulk' | 'serialized'

/**
 * Condition of the part across its lifecycle:
 * - 'new': Factory new part
 * - 'used': Previously deployed but functional
 * - 'donor': Kept for spare donor components/sub-assemblies
 * - 'obsolete': Deprecated or discontinued by manufacturer
 * - 'scrap': End-of-life disposal ("can be get rid of")
 */
export type PartLifecycleCondition = 'new' | 'used' | 'donor' | 'obsolete' | 'scrap'

/**
 * Operational state for serialized parts:
 * - 'working': Fully operational and verified
 * - 'in_service': In service / maintenance (external or internal)
 * - 'evaluation': Waiting for evaluation if serviceable
 * - 'broken': Broken or defective
 */
export type PartOperationalState = 'working' | 'in_service' | 'evaluation' | 'broken'

export type PartOwnerType = 'user' | 'organization'

export interface PartOwner {
  type: PartOwnerType
  id: string
  name: string
  email?: string
}

/**
 * Mandatory cost center fields when using/consuming a part.
 */
export interface PartUsageCostCenter {
  prodLine?: string // e.g. "Line 1 - Battery Cell Stacking"
  project?: string // e.g. "PRJ-2026-NMC-EXPANSION"
  department?: string // e.g. "Assembly Automation & Robotics"
  technician?: string
  notes?: string
}

export interface AlternatePartSummary {
  id: string
  name: string
  customIdentifier: string
  quantity: number
  priceEur: number
}

export interface InventoryPart {
  id: string // Object UUID
  customIdentifier: string // Human readable e.g. "ID-00104" or "PRT-OP10-01"
  templateId?: string // Linked AssetTemplate ID (catalogue key) if instantiated from template
  /** Backend template row id the part was logged from (`inventory_items.template_id`, the template's `uuid`). */
  templateUuid?: string
  name: string
  displayName?: string
  category: 'Hardware' | 'Software'
  subCategory?: string
  trackingType: PartTrackingType // 'bulk' | 'serialized'
  serializeOnUse?: boolean // Item property TRUE or FALSE
  condition: PartLifecycleCondition // 'new' | 'used' | 'donor' | 'obsolete' | 'scrap'
  operationalState?: PartOperationalState // 'working' | 'in_service' | 'evaluation' | 'broken'
  manufacturer: {
    id?: string
    name: string
  }
  supplier?: {
    id?: string
    name: string
  }
  owner: PartOwner // De-facto owner is organization owner if not user-assigned
  location: string // Storage warehouse / bin location
  priceEur: number // Base price in EUR
  customCurrency?: string // Live converted currency code (e.g. HUF, USD, GBP)
  priceCustomCurrency?: number // Calculated price in custom currency
  estimatedResellPriceEur: number // Calculated via wear depreciation math or explicit override
  resellPriceOverrideEur?: number // Manual override if set
  wearDepreciationPercentage?: number // 0-100% depreciation factor for scalar calculation
  quantity: number // Fixed to 1 for instantiated serialized items, numeric for bulk (supports floating scalar)
  minQuantity: number // Minimum threshold for stock alerts (supports floating scalar e.g. 1.5, 0.33)
  minQuantityScalar?: number // Floating scalar safety buffer multiplier (default 1.0, e.g. 1.25x)
  effectiveMinQuantity?: number // Calculated threshold = Math.round(minQuantity * (minQuantityScalar || 1.0) * 100) / 100
  maxQuantity?: number
  stockAlertStatus: 'optimal' | 'low_stock' | 'out_of_stock'
  alternatePartIds?: string[]
  alternateParts?: AlternatePartSummary[]
  isMachineLinked?: boolean
  /** Registry placement filter: installed in a machine, in stock, or elsewhere (repair, decommissioned, scrapped). */
  placement?: PartPlacement
  linkedMachineId?: string
  linkedMachineName?: string
  tags?: string[]
  qrCodePayload?: string
  rfidPayload?: string
  serialNumber?: string
  /** Station / machine the part is currently dispatched to, if any. */
  stationId?: string
  /** Template-driven specification values captured when the part was logged. */
  specFields?: Record<string, unknown>
  createdAt: string
  updatedAt: string
}

/** Where an inventory item is (`GET /api/inventory/registry?placement=`). */
export type PartPlacement = 'in_stock' | 'in_machine' | 'elsewhere'

export type PartAuditAction = 
  | 'log_part' 
  | 'bulk_log' 
  | 'use_part' 
  | 'serialize_on_use'
  | 'condition_update' 
  | 'operational_state_update' 
  | 'resell_price_update' 
  | 'relocate' 
  | 'scrap' 
  | 'policy_update'
  /** Backend ledger kinds without a dedicated UI action. */
  | 'restock'
  | 'stock_adjust'

/** One row of the backend's per-item inventory audit (`GET /api/v1/Inventory/{id}/audit`). */
export interface InventoryAuditLog {
  id: string
  action: string
  timestamp: string
  details?: string
  previousQuantity?: number
  newQuantity?: number
  performedBy?: string
  costCenter?: string
}

export interface PartAuditRecord {
  id: string
  partId: string
  partIdentifier: string
  partName: string
  action: PartAuditAction
  timestamp: string
  actorId: string
  actorName: string
  quantityDelta?: number
  costCenter?: PartUsageCostCenter
  wbsElement?: string
  previousState?: Record<string, any>
  newState?: Record<string, any>
  notes?: string
}

// --------------------------------------------------------------------------
// Asset Templating with Inheritance & Instances (docs/TODO/inventory.TODO.md)
// --------------------------------------------------------------------------

/** Value types a template's instance-specific field can collect. */
export type AssetTemplateFieldType = 'string' | 'number' | 'boolean' | 'date' | 'select'

export interface AssetTemplateFieldSchema {
  key: string
  label: string
  type: AssetTemplateFieldType
  /** Optional unit shown next to the field label (e.g. `V`, `mm`). */
  unit?: string
  options?: string[]
  defaultValue?: any
  required?: boolean
  description?: string
}

/** Values every instance of a template inherits. */
export interface AssetTemplateFixedFields {
  manufacturer: string
  supplier?: string
  category: string
  basePriceEur: number
  specs: Record<string, any>
  defaultOwner: PartOwner
}

/** Alias kept for the template editor: one instance-specific field of a template. */
export type AssetTemplateSchemaField = AssetTemplateFieldSchema

export interface AssetTemplateDefinition {
  id: string
  /** Backend row id (read-only): what parts logged from the template carry as `templateUuid`. */
  uuid?: string
  name: string
  topLevelCategory: 'Hardware' | 'Software'
  extendsTemplateId?: string // ID of parent template for inheritance
  identifierPattern: string // Template string e.g. "ID-{number}", "MTR-{number}", "{uuid}"
  sequentialCounter: number
  description: string
  icon?: string
  fixedFields: AssetTemplateFixedFields
  instanceSpecificFieldsSchema: AssetTemplateFieldSchema[]
  instances?: InventoryPart[]
  tags?: string[]
  createdAt: string
  updatedAt: string
}

// --------------------------------------------------------------------------
// Machine Document Import Types (ChatGPT / LLM / BOM JSON)
// --------------------------------------------------------------------------

export interface MachineDocumentImportItem {
  /** The id the document gives the part (`externalId` / `id`); otherwise the BFF derives a stable one. */
  externalId?: string
  name: string
  category: 'Hardware' | 'Software'
  manufacturer: string
  modelNumber?: string
  serialNumber?: string
  /** Software version / firmware (Software parts). */
  version?: string
  quantity: number
  location?: string
  estimatedPriceEur?: number
  childComponents?: MachineDocumentImportItem[] // Supports modular/split controller IPC assets
  specs?: Record<string, any>
}

/**
 * Body of `POST /api/inventory/machine-import` (BFF): the machine is addressed by its external id
 * (backend `POST /api/v1/inventory/machine-import` creates or updates by external id), or an existing
 * machine by `machineId` (it adopts the external id when it has none; `name` may then be left empty
 * to keep its name); `dryRun` previews without writing.
 */
export interface MachineDocumentImportPayload {
  machine: {
    externalId: string
    machineId?: string
    name: string
    customIdentifier?: string
    machineType?: string
    serialNumber?: string
    plantId?: string
  }
  source: 'chatgpt' | 'llm' | 'bom_text' | 'json' | 'erp' | 'bom'
  rawContent?: string
  parsedItems?: MachineDocumentImportItem[]
  dryRun?: boolean
}

export type MachineImportAction = 'Create' | 'Update' | 'Unchanged'

/** The backend's `MachineImportResultDto` (also for the dry run), plus the BFF's part count. */
export interface MachineDocumentImportResult {
  success: boolean
  /** Parts sent, children included. */
  partCount: number
  dryRun: boolean
  machinesCreated: number
  machinesUpdated: number
  machinesUnchanged: number
  partsCreated: number
  partsUpdated: number
  partsUnchanged: number
  machines: Array<{
    externalId: string
    action: MachineImportAction
    /** Null for a machine a dry run would create. */
    machineId: string | null
    /** `MachineId` / `ExternalId`: how the existing machine was found; null for a new machine. */
    matchedBy: 'MachineId' | 'ExternalId' | null
    /** The machine had no external id and takes the import's. */
    externalIdAdopted: boolean
    name: string
    parts: Array<{
      externalId: string
      parentExternalId: string | null
      action: MachineImportAction
      /** Null for a part a dry run would create. */
      partId: string | null
      name: string
      category: string
    }>
  }>
}

// --------------------------------------------------------------------------
// Machine Spare Parts & Policy System (docs/TODO/inventory.TODO.md)
// --------------------------------------------------------------------------

export interface MachineSparePartItem {
  id: string
  machineId: string
  machineName: string
  partId: string
  partName: string
  customIdentifier: string
  unitsPerMachine: number // Quantity of this part installed per machine
  fractionalRatio: number // e.g. 1/3 = 0.3333 (1 spare per 3 machines in production)
  minQuantity?: number // Optional base minimum spare quantity (supports floating scalar e.g. 1.5)
  minQuantityScalar?: number // Floating safety buffer scalar multiplier (default 1.0, e.g. 1.25x)
  effectiveMinQuantity?: number // Calculated minimum spares = Math.round((minQuantity * (minQuantityScalar || 1.0)) * 100) / 100
  upperBoundQuantity?: number // Hard cap overriding calculated fractional policy
  upperBoundCostEur?: number // Hard cost cap overriding calculated fractional policy
  activeMachinesInProduction: number
  requiredSparesCalculated: number // ceil(activeMachinesInProduction * fractionalRatio) capped by upper bounds
  onHandSpares: number
  alternativeSparesAvailable: number
  coverageStatus: 'covered' | 'shortage' | 'critical' | 'surplus'
  unitPriceEur: number
  totalHoldingValuationEur: number
  alternatePartIds?: string[]
}

export interface SparePartsReportingSummary {
  totalDefinedSpareParts: number
  totalCovered: number
  totalShortages: number
  criticalShortages: number
  totalHoldingValuationEur: number
  currencyConversions: {
    HUF: number
    USD: number
    GBP: number
  }
}

// --------------------------------------------------------------------------
// RBAC Roles
// --------------------------------------------------------------------------

export type InventoryRbacRole = 'use_part' | 'log_part' | 'inventory_manager'

// --------------------------------------------------------------------------
// 3D CAD & Digital Twin Identities
// --------------------------------------------------------------------------

export interface Cad3dTransform {
  x: number
  y: number
  z: number
  rotationX: number
  rotationY: number
  rotationZ: number
  scale?: number
}

export interface Cad3dBoundingBox {
  minX: number
  minY: number
  minZ: number
  maxX: number
  maxY: number
  maxZ: number
}

export interface PdfNodeLocation {
  documentId: string
  pageNumber: number
  x: number
  y: number
  width: number
  height: number
}

export interface EplanCadReference {
  deviceTag?: string
  locationAspect?: string
  drawingPage?: string
  functionText?: string
  cadHandle?: string
  cadBlockName?: string
  bomPosition?: string
  referenceDesignator?: string
  pdfLocation?: PdfNodeLocation
  // 3D CAD Digital Twin Properties
  model3dUrl?: string
  cad3dNodePath?: string
  cad3dMeshId?: string
  localTransform?: Cad3dTransform
  boundingBox3d?: Cad3dBoundingBox
}

export interface ComponentRecipe {
  id: string
  recipeCode: string
  name: string
  description?: string
  category: 'Hardware' | 'Software' | 'Mechanical' | 'Consumable'
  manufacturer?: string
  modelNumber?: string
  baseCostEur?: number
  autoTags?: string[]
  eplanCadDefaults?: EplanCadReference
  createdAt?: string
  updatedAt?: string
}

export interface MachineComponentSlot {
  id: string
  machineId: string
  name: string
  functionalSlotIdentifier: string
  category: 'Hardware' | 'Software' | 'Mechanical' | 'Consumable'
  componentRecipeId?: string
  currentPartId?: string
  currentPartSerialNumber?: string
  tags?: string[]
  attributes?: Record<string, any>
  eplanCadRef?: EplanCadReference
  installedAt?: string
  updatedAt?: string
}

export interface ComponentPartHistory {
  id: string
  componentSlotId: string
  partId: string
  serialNumber: string
  installedAt: string
  removedAt?: string
  reason?: string
}

export interface StationInstalledPartDto {
  id: string
  name: string
  displayName?: string
  serialNumber?: string
  equipmentStatus?: string
  technology?: string
  storageLocation?: string
  itemType: string
  manufacturerName?: string
  cad3dNodePath?: string
  functionalSlotIdentifier?: string
  cadReference?: EplanCadReference
}

export interface StationComponentTreeDto {
  stationId: string
  stationName: string
  displayName?: string
  customIdentifier?: string
  machineType?: string
  groupId?: string
  model3dUrl?: string
  controllers: any[]
  installedParts: StationInstalledPartDto[]
  totalComponentsCount: number
}

