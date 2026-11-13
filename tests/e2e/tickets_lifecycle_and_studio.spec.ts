import { test, expect, type Page } from '@playwright/test'

/**
 * Lets the page finish its first requests. The tickets pages keep polling and hold a SignalR
 * connection, so the network is not always idle within the test timeout: wait at most 15 s.
 */
async function settle(page: Page) {
  await page.waitForLoadState('networkidle', { timeout: 15_000 }).catch(() => {})
}

test.describe('Tickets Lifecycle & Incident Studio E2E', () => {
  test.beforeEach(async ({ context, page }) => {
    await context.addCookies([
      { name: 'heimdall_test_session', value: 'true', domain: 'localhost', path: '/' }
    ])
    await page.goto('/dashboard/tickets')
    await settle(page)
  })

  test('renders tickets management dashboard with rollups and filter actions', async ({ page }) => {
    await expect(page.getByRole('heading', { name: /maintenance & floor incidents/i })).toBeVisible({ timeout: 10000 })

    // Verify primary action buttons
    const newIncidentBtn = page.getByRole('link', { name: /report incident|new ticket/i }).first()
    await expect(newIncidentBtn).toBeVisible()

    // Verify quick navigation to full pages (templates, delegations, machine groups)
    // The templates catalog link sits in the "Settings & Views" menu.
    await page.getByRole('button', { name: /settings & views/i }).click()
    await expect(page.getByRole('menuitem', { name: /ticket templates catalog/i })).toBeVisible()
    await page.keyboard.press('Escape')

    // Test filter pills (e.g. All, Open, Critical)
    const allFilter = page.getByRole('button', { name: /all tickets|all/i }).first()
    if (await allFilter.isVisible()) {
      await allFilter.click()
      await page.waitForTimeout(300)
    }
  })

  test('navigates to /dashboard/tickets/new dedicated studio and dispatches incident', async ({ page }) => {
    await page.goto('/dashboard/tickets/new')
    await settle(page)

    // Verify Page Header and Breadcrumbs
    await expect(page.getByRole('heading', { name: /report maintenance incident/i })).toBeVisible({ timeout: 10000 })
    await expect(page.getByText(/Report New Incident/i)).toBeVisible()

    // Priority Selection - Select Critical
    const criticalBtn = page.getByRole('button', { name: /critical/i }).first()
    if (await criticalBtn.isVisible()) {
      await criticalBtn.click()
      await page.waitForTimeout(200)
    }

    // Toggle Line-Stop
    const lineStopToggle = page.locator('button[role="switch"], input[type="checkbox"]').first()
    if (await lineStopToggle.isVisible()) {
      await lineStopToggle.click()
      await page.waitForTimeout(200)
    }

    // Fill Title and Description using matching placeholders
    const titleInput = page.locator('input[placeholder*="Spindle"], input[placeholder*="title"], input[id*="title"]').first()
    await expect(titleInput).toBeVisible({ timeout: 5000 })
    await titleInput.fill('E2E Automated Spindle Bearing Anomaly')

    const descInput = page.locator('textarea').first()
    await expect(descInput).toBeVisible({ timeout: 5000 })
    await descInput.fill('Vibration telemetry breached 8.5 mm/s limit. Urgent inspection required.')

    // Submit Dispatch Button
    const submitBtn = page.getByRole('button', { name: /dispatch incident ticket/i })
    await expect(submitBtn).toBeVisible()
    await submitBtn.click()

    // Verify Toast and navigation back to tickets
    await expect(page.getByText(/incident reported|ticket dispatched|successfully/i).first()).toBeVisible({ timeout: 10000 })
  })

  test('navigates to dedicated /dashboard/tickets/[id] resolution page with zero modal dialogs', async ({ page }) => {
    // Ticket ids are backend GUIDs and numbers TKT-<hex>: open the first ticket of the list.
    // The row is not a link: a click before hydration does nothing, so click until the page changes.
    await expect(async () => {
      await page.locator('table tbody tr').first().click()
      await page.waitForURL(/\/dashboard\/tickets\/[0-9a-f-]{36}/i, { timeout: 3000 })
    }).toPass({ timeout: 30_000 })
    await settle(page)

    // Verify the ticket number (TKT-<hex>)
    await expect(page.getByText(/TKT-[0-9A-F]{6,}/).first()).toBeVisible({ timeout: 10000 })

    // A line-stop ticket shows its alarm banner
    const lineStopBanner = page.getByText(/line-stop alarm active|production halted/i).first()
    if (await lineStopBanner.count()) await expect(lineStopBanner).toBeVisible()

    // Verify Resolution / Status transition actions exist
    const actionButtons = page.locator('button:has-text("Investigation"), button:has-text("Resume"), button:has-text("Hold"), button:has-text("Resolve"), button:has-text("Escalate")')
    await expect(actionButtons.first()).toBeVisible()

    // Verify Zero blocking backdrop overlays
    const modalBackdrops = page.locator('.fixed.inset-0.bg-background\\/80, .fixed.inset-0.bg-black\\/80')
    await expect(modalBackdrops).toHaveCount(0)
  })

  test('opens in-page split inspector workbench on /dashboard/tickets without blocking modal backdrops', async ({ page }) => {
    // Enable Split View mode toggle
    const splitBtn = page.getByRole('button', { name: /split/i })
    await expect(splitBtn).toBeVisible({ timeout: 10000 })
    await splitBtn.click()
    await page.waitForTimeout(300)

    // Click on ticket details button
    const detailsBtn = page.getByRole('button', { name: /view ticket details/i }).first()
    await expect(detailsBtn).toBeVisible({ timeout: 5000 })
    await detailsBtn.click()
    await page.waitForTimeout(400)

    // Verify Split Workbench or Inspector is mounted
    await expect(page.getByText(/TKT-[0-9A-Z]{6,}/i).first()).toBeVisible()

    // Verify page background is NOT obscured by modal backdrop
    const modalBackdrops = page.locator('.fixed.inset-0.bg-background\\/80')
    await expect(modalBackdrops).toHaveCount(0)
  })

  test('navigates to /dashboard/tickets/templates full page and opens drawer workbench', async ({ page }) => {
    await page.goto('/dashboard/tickets/templates')
    await settle(page)

    // Verify Template Manager Header
    await expect(page.getByRole('heading', { name: /ticket templates catalog|ticket templates/i })).toBeVisible({ timeout: 10000 })

    // Click "New Template" button
    const newTemplateBtn = page.getByRole('button', { name: /new template/i })
    await expect(newTemplateBtn).toBeVisible()
    await newTemplateBtn.click()
    await page.waitForTimeout(400)

    // Verify drawer opened with form fields
    await expect(page.getByText(/create 4-tier ticket template/i)).toBeVisible({ timeout: 5000 })
    await expect(page.getByRole('button', { name: /cancel/i })).toBeVisible()

    // Verify no blocking backdrop overlay
    const modalBackdrop = page.locator('.fixed.inset-0.bg-background\\/80')
    await expect(modalBackdrop).toHaveCount(0)

    // Close drawer
    await page.getByRole('button', { name: /cancel/i }).click()
    await page.waitForTimeout(300)
  })
})
