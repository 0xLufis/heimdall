import { test, expect } from '@playwright/test'

test.describe('Machines Directory & CAD Plant Topology E2E', () => {
  test.beforeEach(async ({ context }) => {
    await context.addCookies([
      { name: 'heimdall_test_session', value: 'true', domain: 'localhost', path: '/' }
    ])
  })

  test('loads the machine directory as a table and switches view modes', async ({ page }) => {
    await page.goto('/dashboard/machines', { waitUntil: 'domcontentloaded' })
    await page.waitForTimeout(600)

    await expect(page.getByRole('heading', { level: 1, name: /^machines$/i })).toBeVisible({ timeout: 10000 })

    // Default view: a table grouped by line, every station a row that links to its page.
    const table = page.getByTestId('machine-table')
    await expect(table).toBeVisible({ timeout: 10000 })
    await expect(table.getByRole('columnheader', { name: /station/i })).toBeVisible()
    await expect(table.locator('a[href^="/dashboard/machines/"]').first()).toBeVisible()

    // Cards remain as an optional view.
    await page.getByRole('radio', { name: /cards/i }).click()
    await expect(page).toHaveURL(/view=machines/)
    await expect(page.getByRole('button', { name: /^Open station /i }).first()).toBeVisible({ timeout: 10000 })

    await page.getByRole('radio', { name: /lines/i }).click()
    // Line groups are named by the data ("Line 06 - ...") or "Unassigned Line".
    await expect(page.getByText(/Line \d+|Unassigned Line/i).first()).toBeVisible()
  })

  test('a station row opens the station page; tabs are linkable', async ({ page }) => {
    await page.goto('/dashboard/machines', { waitUntil: 'domcontentloaded' })
    const link = page.getByTestId('machine-table').locator('a[href^="/dashboard/machines/"]').first()
    await expect(link).toBeVisible({ timeout: 10000 })
    await link.click()
    await page.waitForURL(/\/dashboard\/machines\/[^/?]+$/)
    await expect(page.getByTestId('machine-title')).toBeVisible({ timeout: 10000 })
    await expect(page.getByTestId('station-live')).toBeVisible()

    await page.getByRole('tab', { name: /hardware/i }).click()
    await expect(page).toHaveURL(/tab=hardware/)
    await expect(page.getByTestId('station-hardware')).toBeVisible()
    await page.reload({ waitUntil: 'domcontentloaded' })
    await expect(page.getByTestId('station-hardware')).toBeVisible({ timeout: 10000 })
  })

  test('the quick view is a non-blocking drawer that links to the station page', async ({ page }) => {
    await page.goto('/dashboard/machines', { waitUntil: 'domcontentloaded' })
    const quickView = page.getByTestId('machine-quick-view').first()
    await expect(quickView).toBeVisible({ timeout: 10000 })
    await quickView.click()

    const workbench = page.getByRole('dialog').filter({ hasText: /Controller Diagnostics|Hardware Topology/i })
    await expect(workbench).toBeVisible({ timeout: 8000 })
    await expect(workbench.getByTestId('workbench-open-page')).toHaveAttribute('href', /\/dashboard\/machines\/.+/)
    // No dark blocking overlay backdrop
    await expect(page.locator('.fixed.inset-0.bg-black\\/80')).toHaveCount(0)
    await workbench.getByRole('button', { name: 'Close workbench' }).click()
    await expect(workbench).toBeHidden()
  })

  test('old deep links redirect to the station page', async ({ page }) => {
    await page.goto('/dashboard/machines', { waitUntil: 'domcontentloaded' })
    const href = await page.getByTestId('machine-table').locator('a[href^="/dashboard/machines/"]').first().getAttribute('href')
    const id = href!.split('/').pop()!
    await page.goto(`/dashboard/machines?search=x&tree=${id}`, { waitUntil: 'domcontentloaded' })
    await page.waitForURL(new RegExp(`/dashboard/machines/${id}$`))
    await page.goto(`/dashboard/machines?decommission=${id}`, { waitUntil: 'domcontentloaded' })
    await page.waitForURL(new RegExp(`/dashboard/machines/${id}\\?tab=lifecycle$`))
  })
})
