import { describe, it, expect } from 'vitest'
import fs from 'node:fs'
import path from 'node:path'
import { isDevFeaturesBuild, DEV_FEATURES_BUILD_ENV } from '~/utils/devToolingFlags'

/**
 * Dev features are compiled only into builds with `__HEIMDALL_DEV__` (nuxt.config.ts, module
 * `heimdall-dev-features`). The production output itself is checked by tools/check_frontend_release.py
 * (`just check-release-frontend`); these tests keep the source layout that check relies on.
 */
const WEB_ROOT = path.resolve(__dirname, '../../../src/frontend/web')
const read = (relative: string) => fs.readFileSync(path.join(WEB_ROOT, relative), 'utf-8')
const list = (relative: string) => fs.readdirSync(path.join(WEB_ROOT, relative))

describe('isDevFeaturesBuild', () => {
  it('follows the dev server unless HEIMDALL_DEV_BUILD says otherwise', () => {
    expect(isDevFeaturesBuild({}, true)).toBe(true)
    expect(isDevFeaturesBuild({}, false)).toBe(false)
    expect(isDevFeaturesBuild({ [DEV_FEATURES_BUILD_ENV]: 'true' }, false)).toBe(true)
    expect(isDevFeaturesBuild({ [DEV_FEATURES_BUILD_ENV]: 'false' }, true)).toBe(false)
    // NODE_ENV alone decides nothing: `nuxi build` of a dev checkout is still a production build.
    expect(isDevFeaturesBuild({ NODE_ENV: 'development' }, false)).toBe(false)
  })
})

describe('dev-only server routes and plugins', () => {
  it('live under server/dev, which Nitro does not scan', () => {
    for (const gone of ['server/api/dev', 'server/api/ad-mock', 'server/api/simulator', 'server/api/auth/sso/simulate.post.ts']) {
      expect(fs.existsSync(path.join(WEB_ROOT, gone)), gone).toBe(false)
    }
    for (const plugin of ['ensureAdminUser.ts', 'terminalAuthNotice.ts', 'devtoolsPluginQueueSink.ts']) {
      expect(list('server/plugins'), plugin).not.toContain(plugin)
    }
  })

  it('are each registered (dev builds only) by nuxt.config.ts', () => {
    const config = read('nuxt.config.ts')
    for (const file of [...list('server/dev/handlers'), ...list('server/dev/plugins')]) {
      expect(config, `server/dev file ${file} is not registered in nuxt.config.ts`).toContain(`'${file}'`)
    }
    // Registration sits behind the build decision, and the constant reaches both the app and the BFF.
    expect(config).toMatch(/if \(devBuild\) \{[\s\S]*serverHandlers\.push[\s\S]*nitro\.plugins/)
    expect(config).toContain('nuxt.options.vite.define')
    expect(config).toContain('nuxt.options.nitro.replace')
  })
})
