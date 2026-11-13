import { existsSync } from 'node:fs'
import { defineConfig, devices } from '@playwright/test'
import { E2E_STORAGE_STATE } from '../../../tests/e2e/support/e2eSession'

/**
 * End-to-end suites (`tests/e2e`) against a running dev stack (`just start`: Nuxt on :3000, backend
 * on :5099). Run with `just test-e2e` (see docs/guide/DEV_GUIDE.md).
 *
 * - Browser: the system Chrome (`PLAYWRIGHT_CHROME_PATH`, default `/opt/google/chrome/chrome`), headless,
 *   so no Playwright browser download is needed (air-gapped dev machines). Without that binary
 *   Playwright falls back to its own Chromium, which `bun x playwright install chromium` provides.
 * - Target: `E2E_BASE_URL` (default http://localhost:3000). The suites never start or stop the dev
 *   services; `E2E_START_SERVER=1` lets Playwright start `bun run dev` itself when nothing listens.
 * - Auth: `tests/e2e/global-setup.ts` signs in once through the dev SSO simulation
 *   (`POST /api/auth/sso/simulate`, as `E2E_SSO_EMAIL`, default admin@heimdall.dev) and stores the
 *   state (`E2E_STORAGE_STATE`); every spec starts from it plus the dev bypass cookie
 *   `heimdall_test_session=true`. Without the simulation only the bypass cookie is set and specs that
 *   need a real session skip. Suites that test the real sign-in clear the cookies.
 */

const baseURL = (process.env.E2E_BASE_URL || 'http://localhost:3000').replace(/\/+$/, '')
const chromePath = process.env.PLAYWRIGHT_CHROME_PATH || '/opt/google/chrome/chrome'

export default defineConfig({
  testDir: '../../../tests/e2e',
  globalSetup: '../../../tests/e2e/global-setup.ts',
  outputDir: process.env.E2E_OUTPUT_DIR || 'test-results/e2e',
  fullyParallel: false,
  forbidOnly: !!process.env.CI,
  retries: 0,
  workers: 1,
  reporter: 'list',
  // A cold Nuxt dev server compiles each page on first visit.
  timeout: 60_000,
  use: {
    baseURL,
    headless: true,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    viewport: { width: 1280, height: 800 },
    storageState: E2E_STORAGE_STATE
  },
  projects: [
    {
      name: 'chromium',
      use: {
        ...devices['Desktop Chrome'],
        ...(existsSync(chromePath) ? { launchOptions: { executablePath: chromePath } } : {})
      },
    },
  ],
  ...(process.env.E2E_START_SERVER === '1'
    ? {
        webServer: {
          command: 'bun run dev',
          url: baseURL,
          reuseExistingServer: true,
          timeout: 180 * 1000,
        }
      }
    : {}),
})
