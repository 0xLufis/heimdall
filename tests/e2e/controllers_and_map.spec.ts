import { test, expect } from '@playwright/test'

test.describe('Controllers, Telemetry & Plant Map E2E', () => {
  test.beforeEach(async ({ context }) => {
    await context.addCookies([
      { name: 'heimdall_test_session', value: 'true', domain: 'localhost', path: '/' }
    ])
  })

  test('renders Controller Grid and telemetry metrics on clients page', async ({ page }) => {
    await page.goto('/dashboard/clients')
    await page.waitForLoadState('domcontentloaded')

    await expect(page.getByRole('heading', { level: 1, name: /client pcs/i })).toBeVisible({ timeout: 10000 })
    // Default view: a table whose rows link to the controller pages; cards and map are optional views.
    await expect(page.getByTestId('controller-table')).toBeVisible({ timeout: 10000 })
    await expect(page.getByTestId('clients-view-grid')).toBeVisible()
    await expect(page.getByTestId('clients-view-map')).toBeVisible()
    const row = page.getByTestId('controller-table').locator('a[href^="/dashboard/clients/"]').first()
    if (await row.isVisible()) {
      await row.click()
      await page.waitForURL(/\/dashboard\/clients\/[^/?]+$/)
      await expect(page.getByTestId('controller-title')).toBeVisible({ timeout: 10000 })
    }
  })

  test('switches to Plant Map view and verifies DXF SVG canvas controls', async ({ page }) => {
    await page.goto('/dashboard/map')
    await page.waitForLoadState('domcontentloaded')

    await expect(page.getByRole('heading', { name: /plant layout/i })).toBeVisible({ timeout: 10000 })
    await expect(page.locator('button[title="Zoom In"]')).toBeVisible({ timeout: 10000 })
    await expect(page.locator('button[title="Zoom Out"]')).toBeVisible()
    await expect(page.locator('button[title="Reset Bounds"]')).toBeVisible()
  })
})
