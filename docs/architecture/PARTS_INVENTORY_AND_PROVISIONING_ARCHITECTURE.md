# Parts Inventory, Provisioning & Asset Templates Architecture

## 1. Overview & Architectural Scope

The Heimdall Parts Inventory & Asset Provisioning system decouples factory equipment assets into discrete lifecycle phases:

1. **Warehouse Inventory Stock**: Tracks physical serialized units and bulk consumables maintained on factory shelves prior to machine installation. The parts themselves live in the backend (`/api/v1/inventory`, table `inventory_items`); the BFF maps them through `inventoryBackend.ts`.
2. **Dedicated Provisioning Workstation**: High-speed shop-floor terminal enforcing strict cost center accountability (OR relation: Production Line OR Project OR Department) when parts are dispatched.
3. **Asset Templates & OOP Blueprint Inheritance**: Reusable definitions with fixed OEM specifications, sequential identifier generation schemes (`AST-{number}`), and dynamic instance schemas.
4. **Machine Spare Parts Policies**: Intelligent policy calculation using fractional machine ratios, active production scaling, scalar safety buffers, and budgetary upper bounds.
5. **Canonical Fixtures Architecture**: Deterministic seed system backed by canonical JSON fixtures and `datasetLoader.ts`, removing hardcoded in-memory state. The backend holds suppliers, asset templates and spare-part policies as organization-scoped tables (`inventory_suppliers`, `inventory_asset_templates`, `inventory_spare_part_policies`; `/api/v1/parts-catalogue`, `PartsCatalogueController`, API reference section 1.15) with a bulk import that takes this dataset (`POST /api/inventory/catalogue/import` in the BFF); spare-part coverage is computed there for parts that are backend inventory items. The BFF proxies these routes and adds only template instance counts, a 409 before deleting a template parts still use, and coverage for BFF-only parts; its `partsInventoryStore.ts` holds BFF-only parts, nothing else.

```mermaid
flowchart TD
    subgraph Operations ["Shop-Floor Workstations & Workflows (usePartsInventory)"]
        PWS["PartProvisioningStation.vue<br/>(Cost Center: Line OR Project OR Dept)"]
        PIL["inventory/index.vue page<br/>(Bulk & Serialized Inventory)"]
        ATM["AssetTemplatesManager.vue<br/>+ CreateEditTemplateModal.vue"]
        SPM["SparePartsPolicyManager.vue<br/>(Coverage & Shortage Alerts)"]
    end

    subgraph PartsBff ["Nitro BFF: parts on backend data"]
        RegistryApi["/api/inventory/registry<br/>(pages, rollups)"] --> RegistryBridge["inventoryRegistryBackend.ts"]
        PartsApi["/api/inventory/parts (list, log, bulk-log, use),<br/>/lookup, /indexing"] --> Bridge["inventoryBackend.ts<br/>+ inventoryIntake.ts"]
    end

    subgraph Backend ["Backend inventory"]
        InvApi["/api/v1/inventory<br/>(InventoryController)"] --> Items[("PostgreSQL<br/>inventory_items")]
    end

    subgraph Canonical ["Canonical Samples System (Nitro, in memory)"]
        CF["fixtures/canonical_inventory_dataset.json"] --> DL["datasetLoader.ts"]
        DL --> Store["partsInventoryStore.ts"]
        Store --> Templates["Asset Templates Map"]
        Store --> Spares["Spare Parts Policies Map"]
        Store --> Audit["Audit Ledger<br/>(analytics audit logs)"]
    end

    PIL --> PartsApi
    PWS --> PartsApi
    Bridge --> InvApi
    ATM -->|"/api/inventory/templates"| Templates
    SPM -->|"/api/inventory/spare-parts"| Spares
```

---

## 2. Core Data Models & Canonical Dataset

### 2.1 Asset Template Definition (`AssetTemplateDefinition`)

Templates act as object-oriented classes from which physical serialized units are instantiated:

* **`id`**: Unique identifier (e.g. `tmpl-ipc-controller`).
* **`topLevelCategory`**: `Hardware` or `Software`.
* **`extendsTemplateId`**: References parent template for OOP attribute inheritance.
* **`identifierPattern`**: Pattern containing `{number}` (e.g. `IPC-{number}`, `CAM-{number}`).
* **`sequentialCounter`**: Monotonically increasing counter for automatic custom ID assignment. Numbers are reserved only through the backend (`POST /api/v1/parts-catalogue/asset-templates/{id}/next-identifier` → `{ identifier, counter }`, one atomic increment): the BFF reserves one when a part is logged from a template without its own identifier (`POST /api/inventory/parts`, `bulk-log`). The part keeps the link (`templateId` on `POST /api/v1/inventory`, stored as `inventory_items.template_id`, the template's `uuid`; tenant-consistent: a shared template or one of the item's organisation, also enforced by a trigger), so serialize-on-use needs no `templateId` from the client: the backend names a unit split off a template-linked bulk item with the template's next identifier inside the split's transaction (`IAssetTemplateNumbering`, shared with `next-identifier`). Template instances are the backend parts linked by `uuid` plus the BFF's legacy parts; a template with backend items cannot be deleted (409). The intake forms show the pattern (`IPC-####`) instead of guessing the next number.
* **`fixedFields`**: Common specifications shared by all units (`manufacturer`, `supplier`, `basePriceEur`, `specs`, `defaultOwner`).
* **`instanceSpecificFieldsSchema`**: Schema definitions for fields supplied during individual unit intake (`key`, `label`, `type`, `required`, `defaultValue`, `options`).

### 2.2 Inventory Part (`InventoryPart`)

Represents an individual physical unit or bulk stock item. Parts are read from the backend (`BaseInventoryItem`): `toInventoryPart` maps its `condition` (Refurbished reads as `used`; rows without one derive it from `equipmentStatus`), `createdAt` / `updatedAt` and derives `operationalState` from `equipmentStatus`; the backend has no wear or resell price, so those stay at the purchase price. Edits send `minStockThreshold` (bulk) and the manufacturer by name.

* **`trackingType`**:
  * `serialized`: Distinct unit with quantity = 1, unique serial number, individual wear depreciation, and operational state transitions.
  * `bulk`: Batch-counted consumables with continuous stock quantity management.
* **`condition`**: Lifecycle physical health (`new`, `used`, `donor`, `obsolete`, `scrap`).
* **`operationalState`**: Functional readiness (`working`, `in_service`, `broken`, `evaluation`).
* **`minQuantityScalar` & `effectiveMinQuantity`**:
  $$\text{effectiveMinQuantity} = \text{round}(\text{minQuantity} \times \text{minQuantityScalar}, 2)$$
  Provides dynamic safety buffer multipliers for critical lines.
* **`wearDepreciationPercentage` & `estimatedResellPriceEur`**:
  $$\text{estimatedResellPriceEur} = \text{basePriceEur} \times \left(1 - \frac{\text{wearDepreciationPercentage}}{100}\right)$$

### 2.3 Machine Spare Part Policy (`MachineSparePartItem`)

Defines the plant spare stocking requirement:

* **`fractionalRatio`**: Target spare ratio per machine (e.g. `0.25` = 1 spare per 4 machines).
* **`activeMachinesInProduction`**: Count of operating machine hosts.
* **`requiredSparesCalculated`**:
  $$\text{Calculated} = \max\left(\lceil \text{activeMachines} \times \text{fractionalRatio} \rceil, \lceil \text{effectiveMin} \rceil\right)$$
* **Upper Bound Overrides**:
  * `upperBoundQuantity`: Hard limit on max spares ordered regardless of formula.
  * `upperBoundCostEur`: Hard financial ceiling on holding valuation.

---

## 3. Mandatory Cost Center Validation (Strict OR Relation)

When parts are dispatched or provisioned via `usePart` (`POST /api/inventory/parts/:id/use`, checked by `requireCostCenter` in `server/utils/inventoryBackend.ts`; the route calls `POST /api/v1/inventory/{id}/use` with the cost centre, which decrements bulk stock atomically (409 when short) or marks a serialized part Used / installed, and books the movement in the usage ledger):

* **Validation Rule**:
  $$\text{Valid} \iff (\text{prodLine} \neq \emptyset) \lor (\text{project} \neq \emptyset) \lor (\text{department} \neq \emptyset)$$
* An **AND relation is explicitly rejected**; technicians are not blocked by requiring all three tags simultaneously. Providing any single valid cost center satisfies accounting accountability.

```typescript
const cc = costCenter || {}
if (![cc.prodLine, cc.project, cc.department].some(v => v && String(v).trim())) {
  throw createError({
    statusCode: 400,
    statusMessage: 'Mandatory cost center tagging required: specify at least one of Production Line (prodLine), Project (project), or Department (department).'
  })
}
```

---

## 4. Workstations & User Interfaces

### 4.1 Master Page (`pages/dashboard/inventory/index.vue`)

The inventory module provides 6 primary workspaces with an interactive Hero KPI overview:

1. **Warehouse Inventory** (`pages/dashboard/inventory/index.vue`): Search, filters, bulk/serialized stock badges, and stock alert levels. The registry is paged by the server (section 4.2); the rest of the page loads the full parts list only for the provisioning station.
2. **Provisioning Station** (`PartProvisioningStation.vue`): Interactive workshop terminal for fast part lookup, wear inspection, scalar buffer verification, cost center allocation, and dispatch.
3. **Asset Templates** (`AssetTemplatesManager.vue`): Blueprint manager with tree expansion, OOP inheritance, serialized instance counts, and `CreateEditTemplateModal.vue`.
4. **Spare Parts & Policies** (`SparePartsPolicyManager.vue`): Machine spare coverage reporting, shortage alerts, and ratio/bound tuning.
5. **Production Machines** (`DashboardInventoryTable.vue`): Machine-linked installed assets and CAD component hierarchy.
6. **Audit Ledger** (`PartAuditLogDrawer.vue`): Chronological audit log from the backend usage ledger (consume, restock, adjust, serialize, lifecycle) with cost centre, quantity after and actor; the asset inspector shows the same rows per part.

### 4.2 Server-side registry paging

The registry never loads the whole inventory. `GET /api/v1/inventory/registry` (`InventoryRegistryService`, tenant-filtered) selects every item except stations, applies `category`, `condition`, `operationalState`, the search `q` (ILIKE on name, display name, serial number, storage location and manufacturer; the `TrigramSearchIndexes` GIN indexes serve it) and the facets `trackingType` / `stockAlert` in SQL, sorts by `identifier`, `name`, `manufacturer`, `location`, `stock` or `price` with the id as tiebreak, and pages with a keyset cursor (sort key + id, bound to sort and direction). Each page carries `total` (the whole filter), `rollups` (the filter without the two facets: the rollup buttons' counts) and registry-wide `kpis`; rows are the minimal `InventoryRegistryRowDto`. Verified on PostgreSQL 18 with 10,000 items: six sorts paged by 500 return every tenant row exactly once in `ORDER BY` order, and the rollups match.

The BFF (`GET /api/inventory/registry`, `server/utils/inventoryRegistryBackend.ts`) maps rows to `InventoryPart` and KPIs to EUR; against a backend without the endpoint it pages the merged parts + stock lists itself with an offset cursor. In the browser, `useInventoryRegistry` holds the loaded pages in order: the count-driven `InventoryTable` (`useVirtualRows`) gets `total` rows of scroll height, shows placeholders for rows not loaded yet and asks for them (`need-rows`), fetched in pages of 100 (up to 500 when the window jumps ahead); the card grid shows the loaded pages with *Show more*. Filters and the debounced search start again at page one. The inspector and the schematic load the whole part by id. Hub `InventoryUpdated` events carry the changed `itemIds`; the window is refetched only when it holds one of them, rows were created / deleted / imported, or an event named none, otherwise only the counts.

---

## 4a. Backend Stock Movements, Ledger & Lifecycle

`InventoryStockService` (`Heimdall.Infrastructure/Services`) owns every stock movement; each writes an `InventoryUsageRecord` (`backend.inventory_usage_records`: kind `Consume` / `Restock` / `Adjust` / `Serialize` / `Lifecycle`, signed quantity delta, stock afterwards, cost center `productionLine` / `project` / `department` / `technician`, ticket, machine, notes, performer, time; tenant-filtered, kept after the item is deleted).

* **Atomic takes**: on PostgreSQL a bulk movement is one conditional `UPDATE inventory_items SET stock_quantity = stock_quantity + delta ... WHERE ... AND stock_quantity + delta >= 0 RETURNING stock_quantity` in the same transaction as its ledger row. Concurrent takes serialize on the row lock, so no update is lost and stock never goes below zero (`409` instead). Verified against PostgreSQL 18 with 80 concurrent takes of 50 units (50 succeed, 30 refused, stock 0, 50 ledger rows). The component swap (`ComponentInventoryBridge.AssignPartAsync`) takes its part through the same path and fails when none is left.
* **Serialized parts**: `use` on a serialized part (quantity 1) sets the condition to `Used` and the status to `InMachine` (with `machineId`) or `Consumed`; scrapped, consumed or decommissioned parts are refused. `serialize` splits one unit off a bulk item into a new serialized item (name, model data, manufacturer, supplier, technology, organization and template link copied; condition `New`); `name` / `displayName` in the request name the unit in the same write (no rename afterwards).
* **Lifecycle condition** (`inventory_items.condition`: `New`, `Used`, `Refurbished`, `Donor`, `Obsolete`, `Scrap`) is independent of the location (`equipment_status`); `Scrap` / `Obsolete` decommission the item unless a status is given. Existing rows were backfilled from their status (`InStorage` = New, decommissioned = Obsolete, else Used).
* `inventory_items.created_at` / `updated_at` are set by the backend (backfilled from the purchase date); stock movements update `updated_at`.
* `PUT /api/v1/inventory/{id}` additionally takes `minStockThreshold` (alias `minQuantity`, null clears), `manufacturer` / `manufacturerId` (id or name, created when unknown, null clears), `supplierId`, `condition` and `costInHUF`; an absolute `stockQuantity` change is booked as an `Adjust` ledger row; negative stock is refused.

## 5. REST & Nitro BFF API Endpoints

The parts routes read and write the backend inventory (`/api/v1/inventory`); templates and spare-part policies are the backend's parts catalogue; the machine import goes to the backend's `POST /api/v1/inventory/machine-import`. Backend endpoints for the stock movements (`ComponentManagement`): `POST /api/v1/inventory/{id}/use|restock|serialize|lifecycle` with `InventoryMovementRequestDto` (`quantity`, cost center flat or as `costCenter { prodLine, project, department, technician, notes }`, `ticketId`, `machineId`, `serialNumber`, `name` and `displayName` of the serialized unit (at most 255 characters, else the bulk item's), `condition`, `equipmentStatus`) answering `{ item, record, serializedItem }`, `409` when stock is short, `400` for an unknown machine or condition; the ledger: `GET /api/v1/inventory/{id}/usage?limit=` and `GET /api/v1/inventory/usage?from=&to=&limit=`. The BFF routes below that still answer 501 or use read-then-write can move to these.

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/inventory/registry` | One page of the registry (`limit`, `cursor`, `sort`, `dir`, `q`, `category`, `trackingType`, `stockAlert`, `condition`, `operationalState`, `currency`) with `total`, `rollups`, `kpis` (backend `GET /api/v1/inventory/registry`; section 4.2) |
| `GET` | `/api/inventory/parts` | The whole filtered parts list with currency conversion & KPIs (backend data; the provisioning station) |
| `POST` | `/api/inventory/parts` | Log new part into stock (creates a backend inventory item; a tenant user without an organisation gets the backend's 403, shown by the intake) |
| `POST` | `/api/inventory/parts/bulk-log` | Batch intake from JSON or tabular format (backend) |
| `POST` | `/api/inventory/parts/:id/use` | Provision part with mandatory OR cost center (`POST /api/v1/inventory/{id}/use`; 409 when the stock is short) |
| `PATCH` | `/api/inventory/parts/:id/patch` | Condition change through `POST /api/v1/inventory/{id}/lifecycle`; operational state, wear and resell price answer 501 (not stored by the backend) |
| `POST` | `/api/inventory/parts/:id/lifecycle` | `in_machine` (Used, InMachine, needs `machineId`), `removed_from_machine` (Used, InStorage), `decommissioned` (Obsolete), `donor`, `scrap` (Scrapped) → `POST /api/v1/inventory/{id}/lifecycle` |
| `POST` | `/api/inventory/parts/:id/serialize-on-use` | Splits one unit off bulk stock into a serialized part (`POST /api/v1/inventory/{id}/serialize` `{ serialNumber, machineId?, name?, displayName? }`; a station or a justification is required). The unit is named in that same call: `customIdentifier` (backend `name`), else for a part logged from a template the backend's next template identifier (reserved in the split's transaction), else the bulk identifier; `name` becomes its display name. The workstation offers an optional *Unit Identifier*. |
| `GET` | `/api/inventory/parts/audit`, `/api/inventory/parts/:id/audit` | Usage ledger (`GET /api/v1/inventory/usage?from=&to=&limit=`, `GET /api/v1/inventory/{id}/usage`) as audit records |
| `GET` | `/api/inventory/templates/tree` | Template hierarchy tree with instantiated units |
| `POST` | `/api/inventory/templates` | Create a new asset template |
| `PATCH` | `/api/inventory/templates/:id` | Update template specs and instance schema |
| `DELETE` | `/api/inventory/templates/:id` | Delete template (safely protected against referenced items) |
| `GET` | `/api/inventory/spare-parts` | Spare parts policy list and coverage calculation |
| `POST` | `/api/inventory/machine-import` | Machine document import (ChatGPT / LLM JSON, BOM lines `name \| manufacturer \| quantity \| location`). Body `{ machine: { externalId, machineId?, name, customIdentifier?, machineType?, serialNumber?, plantId? }, rawContent \| parsedItems, source?, dryRun? }`; the BFF parses the document (`server/utils/machineDocumentImport.ts`) into parts and children with stable external ids (the document's own `externalId`/`id`, else manufacturer + model or name, repeats `-2`…, children `<parent>/<child>`) and calls `POST /api/v1/inventory/machine-import` as the caller; answers the backend's `MachineImportResultDto` plus `partCount`. The inventory page's *Machine Import* drawer targets an existing machine (searched by name / identifier / external id, sent as `machineId`; one without an external id adopts the one entered, prefilled with its identifier) or a new machine (external id + name), runs a dry run first (Create / Update / Unchanged per machine and part, and whether the machine is new, selected or found by external id and adopts the id) and imports only what was previewed. One request is one machine: a document over 2,000,000 characters or with more than 2000 parts (children included, the backend's per-machine limit) is refused with `413` before the backend is called (split it into several imports); within those limits the BFF waits up to 120 s for the backend (`backendFetch` `timeoutMs`; default 10 s, `504` when exceeded) because the backend writes the whole import in one transaction. The BFF does not batch: batches would break the all-or-nothing import and the single dry-run preview. |
