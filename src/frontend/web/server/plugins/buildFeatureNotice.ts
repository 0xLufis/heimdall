import { switchesIgnoredByBuild } from '../../app/utils/devToolingFlags'

/**
 * Says once, at start-up, that dev / debug switches are set on a build without those features (a production
 * `nuxi build`): they are ignored. Dev and debug features are compiled only into dev builds (`__HEIMDALL_DEV__`).
 */
export default defineNitroPlugin(() => {
  const ignored = switchesIgnoredByBuild(process.env, __HEIMDALL_DEV__)
  if (ignored.length > 0) {
    console.warn(
      `[heimdall-build] ${ignored.join(', ')} set, but this is a release build without dev or debug features: ignored. ` +
      'Build with HEIMDALL_DEV_BUILD=true for a dev-feature build (docs/guide/CONFIGURATION_REFERENCE.md).'
    )
  }
})
