import { randomUUID } from 'node:crypto'
import { organizationPartitions } from './organizationPartitions'

/**
 * Process-local skills catalog & personnel certification store backing `server/api/skills/**`.
 *
 * Formerly `componentsAndDelegationsStore.ts`: component recipes, delegation recipes and the machine
 * quadrants moved to the .NET backend (routes call it via `backendFetch`); only skills remain here
 * until the skills routes are migrated to the backend SkillsController.
 */

export interface SkillDefinitionEntry {
  id: string
  code: string
  name: string
  description?: string
  category: 'Certification' | 'TechnologyKnowHow' | 'MachineAuthorization' | 'SafetyClearance'
  issuer?: string
  validityMonths?: number
  createdAt: string
}

const SEED_SKILLS: SkillDefinitionEntry[] = [
  {
    id: 'skill-laser-4',
    code: 'CERT-LASER-4',
    name: 'Laser Class 4 Safety Officer Certification',
    description: 'Certified laser safety officer authorized to service enclosed high-power fiber laser cells',
    category: 'SafetyClearance',
    issuer: 'TÜV Rheinland / DGUV',
    validityMonths: 24,
    createdAt: '2025-01-01T00:00:00Z'
  },
  {
    id: 'skill-twincat3',
    code: 'SKILL-TWINCAT3',
    name: 'Beckhoff TwinCAT 3 Motion Specialist',
    description: 'Authorized engineer for NC PTP axis configuration, kinematics, and structured text modification',
    category: 'TechnologyKnowHow',
    issuer: 'Beckhoff Automation Academy',
    validityMonths: 36,
    createdAt: '2025-01-01T00:00:00Z'
  },
  {
    id: 'skill-cognex-ai',
    code: 'CERT-COGNEX-DEV',
    name: 'Cognex VisionPro AI Developer',
    description: 'Deep learning vision model training, calibration, and classification tuning clearance',
    category: 'Certification',
    issuer: 'Cognex Corporation',
    validityMonths: 36,
    createdAt: '2025-01-01T00:00:00Z'
  },
  {
    id: 'skill-hv-safety',
    code: 'AUTH-HIGH-VOLT',
    name: 'High Voltage EV Battery Safety Clearance',
    description: 'Authorized qualification to disconnect, inspect, and service battery module electrical interconnects',
    category: 'SafetyClearance',
    issuer: 'DGUV-I 209-093',
    validityMonths: 12,
    createdAt: '2025-01-01T00:00:00Z'
  }
]

class SkillsStore {
  private skills: Map<string, SkillDefinitionEntry> = new Map()

  constructor() {
    this.reset()
  }

  public reset() {
    this.skills.clear()
    for (const sk of SEED_SKILLS) this.skills.set(sk.id, { ...sk })
  }

  // --- Skills Catalog & Personnel Certifications ---
  public getSkillsCatalog(): SkillDefinitionEntry[] {
    return Array.from(this.skills.values())
  }

  public createSkillDefinition(data: Omit<SkillDefinitionEntry, 'id' | 'createdAt'>): SkillDefinitionEntry {
    const id = `skill-${randomUUID().slice(0, 8)}`
    const entry: SkillDefinitionEntry = {
      id,
      ...data,
      code: data.code.toUpperCase().trim(),
      createdAt: new Date().toISOString()
    }
    this.skills.set(id, entry)
    return entry
  }

  public deleteSkillDefinition(id: string): boolean {
    return this.skills.delete(id)
  }
}

/** The no-organisation partition (tests). */
export const skillsStore = new SkillsStore()

/** The organisation's skills (routes: `...For(await organizationKeyFor(event))`). */
export const skillsStoreFor = organizationPartitions(() => new SkillsStore(), skillsStore)
