import { defineNitroPlugin } from 'nitropack/runtime'
import { useDb } from '../../utils/db'
import { eq } from 'drizzle-orm'
import { user, account } from '../../database/drizzle/schema'
import { auth } from '../../utils/auth'
import { featureFlags } from '../../utils/featureFlags'
import { ensureAllBetterAuthProfiles } from '../../utils/authProfiles'
import { asFetchError } from '../../../app/utils/fetchError'

export default defineNitroPlugin(async () => {
  if (!featureFlags.enableDevFeatures) {
    return
  }

  // The sign-in administrator. The seed (`just db-seed`, seed_data/seed_pipeline.py ADMIN_USER) owns
  // this identity: id `usr-admin-primary`, this e-mail, username `admin`, `system_admin`, this password
  // (its stored hash). Better-Auth's sign-up below cannot choose the id, so on a database the seed
  // has not run against yet this plugin creates the same e-mail under a generated id.
  // Which wins: the seed. It deletes every auth.user except `usr-admin-primary` (account, session and
  // member rows cascade) and inserts `usr-admin-primary` with this e-mail and password, so after
  // `just db-seed` the plugin finds the address with a credential account and changes nothing; the
  // login (admin@heimdall.dev or `admin`, AdminPassword123!) keeps working. `just demo-seed` does not
  // touch this account.
  const adminEmail = "admin@heimdall.dev"
  const adminPassword = "AdminPassword123!"
  const adminUsername = "admin"
  // The bootstrap administrator is the platform's `system_admin`, as in the seed
  // (seed_data/seed_pipeline.py) and the master profile catalogue. It used to be created as the
  // legacy `admin` role, which is a platform administrator but fails the backend's
  // ItAdministration, EngineeringAdministration and LineStopRequest policies - so this plugin and
  // the seed kept overwriting each other and the result depended on which ran last.
  const adminRole = "system_admin"

  try {
    const db = useDb()
    const existingUser = await db.select().from(user).where(eq(user.email, adminEmail))
    
    const current = existingUser[0]
    if (!current) {
      const newUser = await auth.api.signUpEmail({
        body: {
          email: adminEmail,
          password: adminPassword,
          name: "System Administrator"
        }
      })
      await db.update(user)
        .set({ username: adminUsername, role: adminRole })
        .where(eq(user.id, newUser.user.id))
      console.info(`[ensureAdminUser] Created the bootstrap administrator ${adminEmail}.`)
    } else {
      const adminId = current.id
      const existingAccount = await db.select().from(account).where(eq(account.userId, adminId))
      if (existingAccount.length === 0) {
        await db.delete(user).where(eq(user.id, adminId))
        const newUser = await auth.api.signUpEmail({
          body: {
            email: adminEmail,
            password: adminPassword,
            name: "System Administrator"
          }
        })
        await db.update(user)
          .set({ username: adminUsername, role: adminRole })
          .where(eq(user.id, newUser.user.id))
        console.info(`[ensureAdminUser] Re-created the bootstrap administrator ${adminEmail} (its credential account was missing).`)
      } else if (!current.username || !current.role || current.role === "admin") {
        // Repair only what is missing or left over from the legacy bootstrap; a role an
        // administrator assigned on purpose is not overwritten on every boot.
        await db.update(user)
          .set({
            username: current.username || adminUsername,
            role: !current.role || current.role === "admin" ? adminRole : current.role
          })
          .where(eq(user.id, adminId))
      }
    }

    // Guarantee no user can exist without a Better-Auth user profile
    await ensureAllBetterAuthProfiles()
  } catch (caught) {
    const err = asFetchError(caught)
    const msg = err?.message || String(caught)
    console.warn(`[ensureAdminUser] Database offline at boot (${msg}). Admin auto-verification deferred.`)
  }
})
