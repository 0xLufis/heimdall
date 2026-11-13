import { test, expect } from '@playwright/test'

test.describe('Better-Auth & Entra ID / Active Directory Security Group Org Governance', () => {
  // Screenshots go to Playwright's output folder (test-results/e2e), not a personal path.

  // The signed-in session and the dev bypass cookie come from global-setup's storage state
  // (dev SSO simulation, tests/e2e/support/e2eSession.ts); no pasted session token.

  test('Security Groups: Evaluates Entra ID / AD groups and maps organizations dynamically', async ({ page }) => {
    await page.goto('/dashboard/security-groups?mock_auth=true', { waitUntil: 'domcontentloaded' })
    await page.waitForTimeout(1200)

    // Verify page header
    await expect(page.getByRole('heading', { name: /Active Directory & Entra ID Security Groups/i })).toBeVisible({ timeout: 10000 })

    // Take full-page baseline screenshot
    await page.screenshot({ path: test.info().outputPath('security_groups_org_mapping_governance.png'), fullPage: true })

    // 1. Click Sally Vance preset
    const sallyPreset = page.getByRole('button', { name: /Sally Vance/i })
    const groupsInput = page.getByPlaceholder(/Paste Group Object IDs/i)
    await expect(sallyPreset).toBeVisible({ timeout: 5000 })
    // A click before hydration is lost: click until the preset's group is the only input line.
    await expect(async () => {
      await sallyPreset.click()
      await expect(groupsInput).toHaveValue('CN=OT-Controls-Engineers,OU=Groups,DC=factory,DC=corp', { timeout: 1500 })
    }).toPass({ timeout: 20000 })

    // Click "Evaluate Claims & Org Provisioning" button
    const evalButton = page.getByRole('button', { name: /Evaluate Claims & Org Provisioning/i })
    await evalButton.click()
    await page.waitForTimeout(800)

    // Assert evaluation results for Sally Vance
    await expect(page.getByText('Line 06 – Battery Module Line').first()).toBeVisible({ timeout: 5000 })
    const matchedRules = page.getByTestId('sandbox-matched-rules')
    await expect(matchedRules.getByText('On-Prem Controls Engineers')).toBeVisible()
    await expect(page.getByText('line-06-battery-module-line').first()).toBeVisible()

    // Capture Sally Vance evaluation sandbox screenshot
    await page.screenshot({ path: test.info().outputPath('security_groups_evaluation_sandbox_sally_vance.png') })

    // 2. Click Root Admin preset
    const rootPreset = page.getByRole('button', { name: /Root Admin/i })
    await rootPreset.click()
    await expect(groupsInput).toHaveValue('9a2f1c8e-3d4b-4f5a-8b1c-7e6d5a4f3b2c')

    // Click Evaluate again
    await evalButton.click()
    await page.waitForTimeout(800)

    // Assert evaluation results for Root Admin
    await expect(page.getByText(/Platform Operations|OT Plant Administrators/i).first()).toBeVisible({ timeout: 5000 })
    await expect(matchedRules.getByText('OT Plant Administrators')).toBeVisible()
    await expect(page.getByText(/platform-operations|owner/i).first()).toBeVisible()

    // Capture Root Admin evaluation sandbox screenshot
    await page.screenshot({ path: test.info().outputPath('security_groups_evaluation_sandbox_root_admin.png') })
  })
})
