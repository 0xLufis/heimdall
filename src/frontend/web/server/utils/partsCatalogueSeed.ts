import type { Supplier } from '../../app/types/inventory'
import { getCanonicalInventoryTemplates, getCanonicalMachineSpareParts } from './datasetLoader'
import type { PartsCatalogueImport } from './partsCatalogueBackend'

/**
 * The parts catalogue the BFF used to seed in memory, kept only for
 * `POST /api/inventory/catalogue/import { seed: true }` (backend upsert by id): four suppliers plus
 * the `templates` and `sparePartsPolicies` of fixtures/canonical_inventory_dataset.json.
 */
export const SEED_SUPPLIERS: Supplier[] = [
  {
    id: 'supp-siemens',
    name: 'Siemens Industry AG',
    website: 'https://siemens.com',
    contactPerson: 'Klaus Meyer',
    email: 'klaus.meyer@siemens.com',
    phoneNumber: '+49 89 636 00',
    leadTimeDays: 5,
    address: 'Werner-von-Siemens-Straße 1, 80333 Munich, Germany',
    notes: 'Strategic tier-1 automation supplier for S7-1500 and Sinamics drives.'
  },
  {
    id: 'supp-beckhoff',
    name: 'Beckhoff Automation GmbH & Co. KG',
    website: 'https://beckhoff.com',
    contactPerson: 'Hans Richter',
    email: 'sales@beckhoff.de',
    phoneNumber: '+49 5246 71 0',
    leadTimeDays: 7,
    address: 'Hülshorstweg 20, 33415 Verl, Germany',
    notes: 'Preferred supplier for EtherCAT fieldbus I/O modules and CX IPCs.'
  },
  {
    id: 'supp-kuka',
    name: 'KUKA Roboter GmbH',
    website: 'https://kuka.com',
    contactPerson: 'Martin Bauer',
    email: 'robotics-support@kuka.com',
    phoneNumber: '+49 821 797 0',
    leadTimeDays: 14,
    address: 'Zugspitzstraße 140, 86165 Augsburg, Germany',
    notes: 'Robotics spare parts and servo wrist assemblies.'
  },
  {
    id: 'supp-festo',
    name: 'Festo SE & Co. KG',
    website: 'https://festo.com',
    contactPerson: 'Eva Klein',
    email: 'pneumatics@festo.com',
    phoneNumber: '+49 711 347 0',
    leadTimeDays: 4,
    address: 'Ruiter Straße 82, 73734 Esslingen am Neckar, Germany',
    notes: 'Pneumatic valves, cylinders, and proportional pressure regulators.'
  }
]

export function partsCatalogueSeed(): Required<PartsCatalogueImport> {
  return {
    suppliers: SEED_SUPPLIERS,
    templates: getCanonicalInventoryTemplates(),
    sparePartsPolicies: getCanonicalMachineSpareParts()
  }
}
