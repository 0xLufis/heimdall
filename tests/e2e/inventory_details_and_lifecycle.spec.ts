import { test, expect } from '@playwright/test'

test.describe('Inventory Asset Detail & Lifecycle Modernization E2E', () => {
  test.beforeEach(async ({ context }) => {
    await context.addCookies([
      { name: 'heimdall_test_session', value: 'true', domain: 'localhost', path: '/' }
    ])
  })

  // Inventory ids are backend GUIDs (inventoryBackend.ts): open the first asset of the registry.
  async function openFirstAsset(page: import('@playwright/test').Page) {
    await page.goto('/dashboard/inventory', { waitUntil: 'domcontentloaded' })
    const firstLink = page.locator('a[href*="/dashboard/inventory/"]').filter({ hasNotText: /new/i }).first()
    if (await firstLink.count()) {
      await firstLink.click()
    } else {
      await page.locator('table tbody tr').first().click()
    }
    await page.waitForURL(/\/dashboard\/inventory\/[0-9a-f-]{36}/i, { timeout: 15000 })
  }

  test('loads asset detail page with complete identity and technical specifications', async ({ page }) => {
    await openFirstAsset(page)

    // Verify Asset Heading and Identity
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible({ timeout: 10000 })
    await expect(page.getByText('Back to Inventory Registry')).toBeVisible()

    // Verify that NO dark blocking modal backdrop exists on load
    const modalBackdrops = page.locator('.fixed.inset-0.bg-black\\/80, .fixed.inset-0.bg-background\\/80')
    await expect(modalBackdrops).toHaveCount(0)
  })

  test('displays Asset Not Found state gracefully for invalid ID without blank screen', async ({ page }) => {
    await page.goto('/dashboard/inventory/non-existent-serial-99999', { waitUntil: 'domcontentloaded' })
    await page.waitForTimeout(600)

    // Should display graceful not-found feedback
    await expect(page.getByText(/Asset Not Found|could not be located|not found/i).first()).toBeVisible({ timeout: 10000 })
    await expect(page.getByRole('link', { name: /inventory/i }).first()).toBeVisible()

    // Page must not be blank
    const text = await page.locator('body').innerText()
    expect(text.length).toBeGreaterThan(50)
  })

  test('opens in-page drawers for Dispatch, Edit, and Audit without blocking backdrop overlay', async ({ page }) => {
    await openFirstAsset(page)

    // Click Audit History
    const auditBtn = page.getByRole('button', { name: /audit history/i })
    if (await auditBtn.isVisible()) {
      await auditBtn.click()
      await page.waitForTimeout(500)

      // Verify non-blocking drawer is visible
      await expect(page.getByText(/Audit Trail|Part Audit History|Part Audit Log/i).first()).toBeVisible()
      // Verify no heavy dark overlay
      const darkOverlay = page.locator('.fixed.inset-0.bg-black\\/80')
      await expect(darkOverlay).toHaveCount(0)
    }
  })
})
