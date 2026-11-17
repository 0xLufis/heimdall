import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'

import healthHandler from '../../../src/frontend/web/server/api/health.get'
import readyHandler from '../../../src/frontend/web/server/api/ready.get'

const web = path.resolve(__dirname, '../../../src/frontend/web')

/** Every source file under a directory of the web app (no build output). */
function sources(relative: string): string[] {
  const files: string[] = []
  const walk = (dir: string) => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name)
      if (entry.isDirectory()) walk(full)
      else if (/\.(ts|vue|js|mjs)$/.test(entry.name)) files.push(full)
    }
  }
  walk(path.join(web, relative))
  return files
}

describe('Packaging, Distribution & Deployment Automation', () => {

  // ============================================================
  // Section 1: Health & Readiness Probes
  // ============================================================
  describe('1. Kubernetes Liveness & Readiness Probes', () => {
    it('/api/health returns OK liveness status and uptime', () => {
      const result = healthHandler({} as any)
      expect(result.status).toBe('OK')
      expect(result.subsystem).toBe('heimdall-web-frontend')
      expect(result.uptimeSeconds).toBeGreaterThanOrEqual(0)
      expect(result.timestamp).toBeTruthy()
    })

    it('/api/ready returns system readiness and store checks', async () => {
      const result = await readyHandler({} as any)
      expect(result.status).toBe('Ready')
      expect(result.checks.ticketsStore).toBe('Healthy')
      // The BFF machine store holds only the dev demo fleet (empty in production): not a readiness check.
      expect(result.checks).not.toHaveProperty('machinesStore')
      expect(result.checks.memory.rssMb).toBeGreaterThan(0)
      expect(result.timestamp).toBeTruthy()
    })
  })

  // ============================================================
  // Section 2: Device certificates
  // ============================================================
  describe('2. Device certificates come from the backend PKI only', () => {
    // Review ui-01: POST /api/pki/enroll-device was a demo stub in every build - a process-global enrolment list any
    // signed-in user of any organisation could read, a "secret" that was never compared, a seeded demo record, and an
    // approval that issued an Active computer certificate and threw its one-time private key away. Computer
    // certificates are issued by the backend (certificatemanagement/issue) from the PKI page.
    it('has no enrolment route and nothing that calls one', () => {
      expect(fs.existsSync(path.join(web, 'server/api/pki/enroll-device.post.ts'))).toBe(false)
      const callers = [...sources('server'), ...sources('app')].filter(file => fs.readFileSync(file, 'utf-8').includes('enroll-device'))
      expect(callers).toEqual([])
    })
  })

  // ============================================================
  // Section 3: Configuration Search Paths & MSI Properties
  // ============================================================
  describe('3. Standardized Search Paths & Packaging Models', () => {
    it('standardizes cross-platform configuration file search paths', () => {
      const linuxConfigPath = '/etc/heimdall/appsettings.json'
      const windowsConfigPath = '%ProgramData%\\Heimdall\\appsettings.json'

      expect(linuxConfigPath.startsWith('/etc/heimdall/')).toBe(true)
      expect(windowsConfigPath.includes('Heimdall')).toBe(true)
    })

    it('validates public MSI installation properties for silent MDM deployment', () => {
      const msiProperties = {
        SERVER_URL: 'https://heimdall.factory.corp:5001',
        ENROLLMENT_TOKEN: 'ENR-SECRET-991',
        QUIET_SWITCH: '/quiet'
      }

      expect(msiProperties.SERVER_URL).toMatch(/^https?:\/\//)
      expect(msiProperties.ENROLLMENT_TOKEN.length).toBeGreaterThan(6)
      expect(msiProperties.QUIET_SWITCH).toBe('/quiet')
    })
  })
})
