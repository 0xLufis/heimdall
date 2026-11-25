import { describe, it, expect } from 'vitest'
import { DEMO_PERSONAS, useAuthSession } from '../../../src/frontend/web/app/composables/useAuthSession'

describe('Enterprise Engineering Org & Inventory Segmentation', () => {
  describe('Engineering Department Titles & Outside Approver Hierarchy', () => {
    it('defines authentic corporate titles for engineering departments and external approvers', () => {
      // Plant Director
      const plantDirector = DEMO_PERSONAS.find(p => p.role === 'plant_director')
      expect(plantDirector).toBeDefined()
      expect(plantDirector?.title).toBe('Plant Director')
      expect(plantDirector?.department).toBe('Plant Management')

      // Plant Engineering Manager
      const engManager = DEMO_PERSONAS.find(p => p.role === 'plant_engineering_manager')
      expect(engManager).toBeDefined()
      expect(engManager?.title).toBe('Plant Engineering Manager')

      // Senior Engineering Manager
      const srEngManager = DEMO_PERSONAS.find(p => p.role === 'senior_engineering_manager')
      expect(srEngManager).toBeDefined()
      expect(srEngManager?.title).toBe('Senior Engineering Manager')

      // IT Site Admin (External approver)
      const itSiteAdmin = DEMO_PERSONAS.find(p => p.role === 'it_site_admin')
      expect(itSiteAdmin).toBeDefined()
      expect(itSiteAdmin?.title).toBe('IT Site Administrator')
      expect(itSiteAdmin?.department).toBe('Industrial IT')

      // Operative Planner (Line Manager for requesting line stops)
      const opPlanner = DEMO_PERSONAS.find(p => p.role === 'operative_planner')
      expect(opPlanner).toBeDefined()
      expect(opPlanner?.title).toBe('Operative Line Planner')
      expect(opPlanner?.department).toBe('Line Operations Planning')
    })

    it('evaluates line stop request and approval capabilities for operative planner and plant engineering manager', () => {
      const { canApproveLineStops, setSimulatedPersona } = useAuthSession()

      // Operative planner can request/approve line stops
      setSimulatedPersona({
        id: 'usr-planner',
        name: 'Eva Nagy',
        email: 'eva.planner@factory.corp',
        role: 'operative_planner'
      })
      expect(canApproveLineStops.value).toBe(true)

      // Plant engineering manager can approve line stops
      setSimulatedPersona({
        id: 'usr-eng-mgr',
        name: 'Marcus Vance',
        email: 'marcus.vance@factory.corp',
        role: 'plant_engineering_manager'
      })
      expect(canApproveLineStops.value).toBe(true)

      // Ordinary technician cannot approve line stops
      setSimulatedPersona({
        id: 'usr-tech',
        name: 'Alex Tech',
        email: 'alex.tech@factory.corp',
        role: 'technician'
      })
      expect(canApproveLineStops.value).toBe(false)
    })

    it('dynamically delegates IT admin capabilities to Heimdall admin via adminRoleDelegation setting', () => {
      const { isItAdmin, setSimulatedPersona, setAdminRoleDelegation } = useAuthSession()

      setSimulatedPersona({
        id: 'usr-admin',
        name: 'Heimdall Admin',
        email: 'admin@factory.corp',
        role: 'heimdall_admin'
      })

      // Default: delegation disabled
      setAdminRoleDelegation({ heimdallAdminIsPseudoItAdmin: false })
      expect(isItAdmin.value).toBe(false)

      // SystemAdmin enables pseudo-IT admin delegation
      setAdminRoleDelegation({ heimdallAdminIsPseudoItAdmin: true })
      expect(isItAdmin.value).toBe(true)
    })
  })
})
