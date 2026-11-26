import { test, expect, type Page } from '@playwright/test'

/**
 * The global launcher (Ctrl/Cmd+K): summon, scope, act, close. Read-only: it navigates and copies,
 * it never changes data. Entity steps use a station the backend search really returns and skip when
 * the database has none.
 */

const dialog = (page: Page) => page.getByRole('dialog', { name: 'Launcher' })
const input = (page: Page) => page.getByTestId('launcher-input')

/** Ctrl+K before hydration is lost: press until the launcher is there. */
async function summon(page: Page) {
  await expect(async () => {
    if (!(await dialog(page).isVisible())) await page.keyboard.press('Control+k')
    await expect(dialog(page)).toBeVisible({ timeout: 1500 })
  }).toPass({ timeout: 30_000 })
  await expect(input(page)).toBeFocused()
}

async function openDashboard(page: Page) {
  await page.goto('/dashboard/overview', { waitUntil: 'domcontentloaded' })
  await expect(page.getByTestId('launcher-trigger').first()).toBeVisible({ timeout: 30_000 })
}

test.describe('Launcher', () => {
  test('summons with Ctrl+K and /, closes with Esc and gives focus back', async ({ page }) => {
    await openDashboard(page)
    await summon(page)
    await expect(input(page)).toHaveAttribute('role', 'combobox')
    await expect(input(page)).toHaveAttribute('aria-expanded', 'true')
    await page.keyboard.press('Escape')
    await expect(dialog(page)).toBeHidden()

    // `/` outside a text field opens it too.
    await page.locator('body').click({ position: { x: 5, y: 5 } })
    await page.keyboard.press('/')
    await expect(dialog(page)).toBeVisible()
    await page.keyboard.press('Escape')
    await expect(dialog(page)).toBeHidden()

    // The sidebar entry opens the same launcher and gets the focus back on close.
    const trigger = page.getByTestId('launcher-trigger').first()
    await trigger.click()
    await expect(dialog(page)).toBeVisible()
    await page.keyboard.press('Escape')
    await expect(dialog(page)).toBeHidden()
    await expect(trigger).toBeFocused()
  })

  test('scopes with a keyword and runs a page result with Enter', async ({ page }) => {
    await openDashboard(page)
    await summon(page)
    await input(page).pressSequentially('g ')
    await expect(page.getByTestId('launcher-scope')).toContainText('Go to page')
    await input(page).pressSequentially('plant map')
    await expect(page.getByRole('option', { selected: true })).toContainText('Plant Map')
    await page.keyboard.press('Enter')
    await page.waitForURL('**/dashboard/map')
    await expect(dialog(page)).toBeHidden()
  })

  test('Backspace leaves the scope; ? lists keywords; = calculates', async ({ page }) => {
    await openDashboard(page)
    await summon(page)
    await input(page).pressSequentially('t ')
    await expect(page.getByTestId('launcher-scope')).toContainText('Tickets')
    await page.keyboard.press('Backspace')
    await expect(page.getByTestId('launcher-scope')).toHaveCount(0)

    await input(page).pressSequentially('?')
    await expect(page.getByTestId('launcher-scope')).toContainText('Help')
    await expect(page.getByRole('listbox')).toContainText('Commands')
    await expect(page.getByRole('listbox')).toContainText('Ctrl/Cmd+K')
    await page.keyboard.press('Backspace')

    await input(page).pressSequentially('=2*(3+4)')
    await expect(page.getByRole('option', { selected: true })).toContainText('14')
    await input(page).fill('')
    await page.keyboard.press('Backspace')
    await expect(page.getByTestId('launcher-scope')).toHaveCount(0)
    // A conversion answers a global query too.
    await input(page).pressSequentially('10 bar to psi')
    await expect(page.getByRole('listbox')).toContainText('145.0377377 psi')
  })

  test('finds a station, opens its action panel and acts', async ({ page, request }) => {
    const res = await request.get('/api/v1/search?q=op&kinds=stations&limit=1')
    const body = res.ok() ? await res.json() : null
    const station = body?.stations?.[0]
    test.skip(!station?.name, 'No station in the database to search for.')

    await openDashboard(page)
    await summon(page)
    await input(page).pressSequentially(`s ${station.name}`)
    const selected = page.getByRole('option', { selected: true })
    await expect(selected).toContainText(station.name, { timeout: 15_000 })
    // Preview pane (wide screen) renders the selected station from the hit.
    await expect(page.getByTestId('launcher-preview')).toContainText(station.name)

    // Tab: the action panel (a menu) with the context-menu actions of the station.
    await page.keyboard.press('Tab')
    const menu = page.getByTestId('launcher-actions')
    await expect(menu).toBeVisible()
    await expect(menu.getByRole('menuitem').first()).toContainText('Open station')
    await expect(menu).toContainText('Copy ID')
    await expect(input(page)).toHaveAttribute('aria-activedescendant', /launcher-action-/)
    // Esc closes the panel, not the launcher.
    await page.keyboard.press('Escape')
    await expect(menu).toBeHidden()
    await expect(dialog(page)).toBeVisible()

    await page.keyboard.press('Enter')
    await page.waitForURL(/\/dashboard\/machines\/[^/?]+$/)
    await expect(dialog(page)).toBeHidden()

    // Recently picked: the empty launcher lists it under Recent.
    await summon(page)
    await expect(page.getByRole('group', { name: 'Recent' })).toContainText(station.name)
  })

  test('runs a command and lists all results of a query', async ({ page }) => {
    await openDashboard(page)
    await summon(page)
    await input(page).pressSequentially('>open plant')
    await expect(page.getByTestId('launcher-scope')).toContainText('Commands')
    await expect(page.getByRole('option', { selected: true })).toContainText('Open plant map')
    await page.keyboard.press('Enter')
    await page.waitForURL('**/dashboard/map')

    await page.goto('/dashboard/search?q=op', { waitUntil: 'domcontentloaded' })
    await expect(page.getByRole('heading', { name: 'Search results' })).toBeVisible({ timeout: 30_000 })
    await expect(page.getByTestId('search-page-input')).toHaveValue('op')
  })
})

test.describe('Launcher on a phone', () => {
  test.use({ viewport: { width: 390, height: 844 } })

  test('opens as a full-screen sheet', async ({ page }) => {
    await page.goto('/dashboard/overview', { waitUntil: 'domcontentloaded' })
    // On a phone the sidebar's search field is off-canvas; the header carries the launcher button.
    await expect(page.getByTestId('launcher-trigger-compact')).toBeVisible({ timeout: 30_000 })
    await expect(async () => {
      await page.getByTestId('launcher-trigger-compact').click()
      await expect(dialog(page)).toBeVisible({ timeout: 1500 })
    }).toPass({ timeout: 30_000 })
    // Measured once the open animation (zoom-in) has finished.
    await expect.poll(async () => (await dialog(page).boundingBox())?.width ?? 0).toBeGreaterThanOrEqual(389)
    await expect.poll(async () => (await dialog(page).boundingBox())?.height ?? 0).toBeGreaterThanOrEqual(800)
    await page.getByRole('button', { name: 'Cancel' }).click()
    await expect(dialog(page)).toBeHidden()
  })
})
