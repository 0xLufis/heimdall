import { test, expect, type Locator, type Page } from '@playwright/test'

/**
 * Opens a System Governance tab. The tabs are plain buttons, so a click before hydration does
 * nothing (the MFA tab stays open): click again until the tab's own content shows.
 */
async function openTab(page: Page, tab: RegExp, content: Locator) {
  await expect(async () => {
    await page.getByRole('tab', { name: tab }).click()
    await expect(content).toBeVisible({ timeout: 2000 })
  }).toPass({ timeout: 30_000 })
}

const ROBOTICS_OU = 'OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp'

test.describe('MFA Policy, AD VLAN Host Import, and PKI Root CA Governance', () => {
  // Mutates shared state: an MFA group rule, a global Read/Write approval of the Robotics OU and its two
  // imported client PCs, the demo CA in the global trust store (the backend then queues a trust bundle
  // push to every agent; Heimdall's own issuing CA is not replaced), a Milling OU rule and the
  // certificates the fleet sync issues. Only against a disposable database.
  test.skip(process.env.E2E_ALLOW_MUTATIONS !== '1', 'mutates the PKI / MFA / AD state; set E2E_ALLOW_MUTATIONS=1 on a disposable database')
  // Screenshots go to Playwright's output folder (test-results/e2e), not a personal path.

  // The signed-in session and the dev bypass cookie come from global-setup's storage state
  // (dev SSO simulation, tests/e2e/support/e2eSession.ts); no pasted session token.

  test('MFA Policy: Displays thresholds, adds custom group rule, and simulates live evaluation', async ({ page }) => {
    await page.goto('/dashboard/admin/system-settings?mock_auth=true', { waitUntil: 'domcontentloaded' })
    await page.waitForTimeout(1000)

    // Verify System Settings header
    await expect(page.getByRole('heading', { name: /System settings/i })).toBeVisible({ timeout: 10000 })

    // Verify MFA Policy Tab is active
    await page.getByRole('tab', { name: /Sign-in & MFA|Authentication & MFA Governance|MFA Policy & Timeout Governance/i }).click()
    await page.waitForTimeout(600)

    // Check table cells & initial rules with exact: true
    await expect(page.getByRole('cell', { name: 'SystemAdministrator', exact: true })).toBeVisible({ timeout: 10000 })
    await expect(page.getByRole('cell', { name: /Always/i }).first()).toBeVisible()
    await expect(page.getByRole('cell', { name: 'Engineer', exact: true })).toBeVisible()
    await expect(page.getByRole('cell', { name: /Once a week/i }).first()).toBeVisible()
    await expect(page.getByRole('cell', { name: 'Technician', exact: true })).toBeVisible()
    await expect(page.getByRole('cell', { name: /Once a month/i }).first()).toBeVisible()

    // Add a custom security group rule
    const groupInput = page.getByPlaceholder(/e\.g\. Quality Assurance/i)
    await groupInput.fill('Quality Assurance Leads')
    await page.getByRole('button', { name: /Enforce Policy Rule|Add Rule/i }).click()
    await page.waitForTimeout(800)

    await expect(page.getByRole('cell', { name: 'Quality Assurance Leads', exact: true }).first()).toBeVisible({ timeout: 5000 })

    // Interactive Sandbox testing: Click preset '35 days ago' -> should trigger MFA challenge
    await page.getByRole('button', { name: '35 days ago' }).click()
    await page.waitForTimeout(600)
    await expect(page.getByText('MFA CHALLENGE REQUIRED')).toBeVisible({ timeout: 5000 })

    // Click preset '10m ago' for Engineer -> should be valid session
    await page.getByRole('button', { name: '10m ago' }).click()
    await page.waitForTimeout(600)
    await expect(page.getByText('MFA SESSION VALID (ACTIVE)')).toBeVisible({ timeout: 5000 })

    // Take screenshot of MFA Governance tab with live sandbox
    await page.screenshot({ path: test.info().outputPath('mfa_governance_and_timeout_thresholds.png'), fullPage: true })
  })

  test('Active Directory: Discovers VLAN-partitioned OUs and executes templating mass import', async ({ page }) => {
    // The backend imports only from OUs approved for Read/Write (ad_ou_governances; the Security Groups
    // page sets it). Approve the one OU this test imports, as the signed-in platform administrator (a
    // global approval). The OU exists both in fixtures/enterprise_plant_dataset.json and in the
    // backend's built-in dev fallback.
    const approval = await page.request.post('/api/v1/activedirectory/ous/approve', {
      data: { ouPath: ROBOTICS_OU, accessLevel: 'read_write', notes: 'e2e: mfa_ad_and_pki_governance' }
    })
    expect(approval.ok(), `OU approval answered ${approval.status()}`).toBeTruthy()

    await page.goto('/dashboard/admin/system-settings?mock_auth=true', { waitUntil: 'domcontentloaded' })

    // Switch to AD Host Discovery tab
    await openTab(page, /Directory & network|Active Directory & Network Segmentation|AD Host Discovery/i, page.getByText(/Active Directory Organizational Units/i).first())

    // Verify VLAN metrics and OU table
    await expect(page.getByText('VLAN 10').first()).toBeVisible({ timeout: 10000 })
    await expect(page.getByText('VLAN 50').first()).toBeVisible()
    await expect(page.getByText('VLAN 20').first()).toBeVisible()

    // Take screenshot of AD OU Tree
    await page.screenshot({ path: test.info().outputPath('ad_host_discovery_and_vlan_separation.png'), fullPage: true })

    // Open Ingestion Wizard Modal
    await page.getByRole('button', { name: /Launch Host Ingestion Wizard|Mass Import via Templating/i }).click()

    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible({ timeout: 5000 })
    await expect(dialog.getByText(/Select Target Organizational Units|Select Active Directory OUs Partitioned by VLAN/i)).toBeVisible()

    // Import only the approved Robotics OU (the wizard preselects every approved OU).
    await dialog.getByRole('button', { name: 'Deselect All' }).click()
    await dialog.getByText(ROBOTICS_OU, { exact: true }).click()

    // Trigger Evaluate Ingestion Preview
    await dialog.getByRole('button', { name: /Evaluate Ingestion Preview|Update Live Preview/i }).click()

    // Screenshot of Mass Import modal with templating rules
    const massImportBtn = dialog.getByRole('button', { name: /Execute Fleet Ingestion \([1-9]\d* Hosts\)/i })
    await expect(massImportBtn).toBeEnabled({ timeout: 10000 })
    await page.screenshot({ path: test.info().outputPath('ad_mass_import_modal_preview.png') })

    // Execute: the wizard shows the backend's result, then closes itself 1.5 s later.
    await massImportBtn.click()
    await expect(dialog.getByText(/Successfully ingested|Successfully processed|Successfully imported/i)).toBeVisible({ timeout: 10000 })
  })

  test('Certificates: Project Root CA inspection, existing cert import, and OU auto-enrollment rule', async ({ page }) => {
    await page.goto('/dashboard/admin/system-settings?mock_auth=true', { waitUntil: 'domcontentloaded' })
    await page.waitForTimeout(1000)

    // Switch to PKI & Certificates tab
    await openTab(page, /^Certificates$|Public Key Infrastructure & Certificates|Project Root CA/i, page.getByText(/Project Root Certificate Authority/i).first())

    // Verify Project Root CA card and thumbprint
    await expect(page.getByText(/Project Root Certificate Authority/i).first()).toBeVisible({ timeout: 10000 })
    await expect(page.getByText(/Active Project Root CA/i).first()).toBeVisible()

    // Take screenshot of PKI tab
    await page.screenshot({ path: test.info().outputPath('project_root_ca_and_ou_certificate_rules.png'), fullPage: true })

    // Open Install External Root CA modal
    await page.getByRole('button', { name: /Install External Root CA|Import Existing Root Certificate/i }).click()
    await page.waitForTimeout(600)

    await expect(page.getByRole('dialog')).toBeVisible({ timeout: 5000 })
    await expect(page.getByText(/Install Corporate Root Certificate Authority|Import Existing Certificate as Project Root CA/i)).toBeVisible()

    // Click Load Industrial Demo CA Template
    await page.getByRole('button', { name: /Load Industrial Demo CA Template|Insert Sample Certificate/i }).click()
    await page.waitForTimeout(400)

    // Real-time verification preview should be visible
    await expect(page.getByText(/Valid X\.509 Certificate Detected/i)).toBeVisible({ timeout: 5000 })

    // Screenshot of Root CA Import Dialog
    await page.screenshot({ path: test.info().outputPath('root_ca_import_dialog.png') })

    // Commit & Activate Root CA
    await page.getByRole('button', { name: /Commit & Activate Root CA|Set as Project Root CA/i }).click()
    await page.waitForTimeout(1200)

    // Verify dialog closed
    await expect(page.getByRole('dialog')).not.toBeVisible({ timeout: 5000 })

    // Test Define OU Enrollment Rule
    await page.getByRole('button', { name: /Define OU Enrollment Rule|Add Assignment Rule/i }).click()
    await page.waitForTimeout(600)
    await expect(page.getByText(/Configure Active Directory Certificate Enrollment Policy|New OU Certificate Assignment Rule/i)).toBeVisible({ timeout: 5000 })

    // Pick sample OU
    await page.getByRole('button', { name: /Milling/i }).first().click()
    await page.waitForTimeout(300)

    await page.getByRole('button', { name: /Commit Policy Rule|Save Assignment Rule/i }).click()
    await page.waitForTimeout(1000)

    // Verify rule is listed (use .first() to handle any potential duplicate match)
    await expect(page.getByRole('cell', { name: /OU=Milling/i }).first()).toBeVisible({ timeout: 5000 })

    // Trigger Synchronize Fleet Certificates
    await page.getByRole('button', { name: /Synchronize Fleet Certificates|Sync & Auto-Enroll/i }).click()
    await page.waitForTimeout(2000)

    // Check that button text returned to normal (sync finished)
    await expect(page.getByRole('button', { name: /Synchronize Fleet Certificates|Sync & Auto-Enroll/i })).toBeVisible({ timeout: 8000 })
  })
})
