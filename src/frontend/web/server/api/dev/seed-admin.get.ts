import { defineEventHandler } from 'h3'
import { useDb } from "../../utils/db"
import { eq } from "drizzle-orm"
import { user, organization, member, account } from "../../database/drizzle/schema"
import { auth } from "../../utils/auth"
import { assertDevFeaturesEnabled } from "../../utils/featureFlags"
import { ensureAllBetterAuthProfiles } from "../../utils/authProfiles"
import { asFetchError } from '../../../app/utils/fetchError'

export default defineEventHandler(async (_event) => {
   assertDevFeaturesEnabled();

   const db = useDb();
   const adminEmail = "admin@heimdall.dev";
   const adminPassword = "AdminPassword123!";
   const adminUsername = "admin";

   try {
      console.log("Ensuring System Admin exists with valid credential...");
      const existingUserRes = await db.select().from(user).where(eq(user.email, adminEmail));

      let adminId = "";
      const existingAdmin = existingUserRes[0];
      if (existingAdmin) {
         adminId = existingAdmin.id;
         const existingAccount = await db.select().from(account).where(eq(account.userId, adminId));
         if (existingAccount.length === 0) {
            await db.delete(user).where(eq(user.id, adminId));
            const newUser = await auth.api.signUpEmail({
               body: {
                  email: adminEmail,
                  password: adminPassword,
                  name: "System Administrator",
               }
            });
            adminId = newUser.user.id;
         }
         await db.update(user)
            .set({ username: adminUsername, role: "system_admin" })
            .where(eq(user.id, adminId));
      } else {
         const newUser = await auth.api.signUpEmail({
            body: {
               email: adminEmail,
               password: adminPassword,
               name: "System Administrator",
            }
         });
         adminId = newUser.user.id;
         await db.update(user)
            .set({ username: adminUsername, role: "system_admin" })
            .where(eq(user.id, adminId));
      }

      console.log("Seeding Mock Organizations...");
      const mockOrgs = [
         { name: "Heimdall Engineering", slug: "engineering" },
         { name: "Plant Operations", slug: "plant-ops" },
         { name: "External Contractors", slug: "external" },
         { name: "Logistics & Supply Chain", slug: "logistics" }
      ];

      for (const org of mockOrgs) {
         const existingOrg = await db.select().from(organization).where(eq(organization.slug, org.slug));
         if (existingOrg.length === 0) {
            const orgId = crypto.randomUUID();
            await db.insert(organization).values({
               id: orgId,
               name: org.name,
               slug: org.slug,
               createdAt: new Date()
            });
            
            await db.insert(member).values({
               id: crypto.randomUUID(),
               organizationId: orgId,
               userId: adminId,
               role: "admin",
               createdAt: new Date()
            });
         }
      }

      console.log("Seeding 90 Enterprise Users (40 Engineers, 10 Managers, 39 Technicians, 1 Admin)...");
      const mockUsers: { name: string; email: string; role: string; username: string }[] = [];

      // 40 Engineers
      for (let i = 1; i <= 40; i++) {
         mockUsers.push({
            name: `Engineer ${i}`,
            email: `engineer${i}@heimdall.dev`,
            role: "engineer",
            username: `eng_${i}`
         });
      }

      // 10 Managers
      for (let i = 1; i <= 10; i++) {
         mockUsers.push({
            name: `Manager ${i}`,
            email: `manager${i}@heimdall.dev`,
            role: "manager",
            username: `mgr_${i}`
         });
      }

      // 39 Technicians
      for (let i = 1; i <= 39; i++) {
         mockUsers.push({
            name: `Technician ${i}`,
            email: `technician${i}@heimdall.dev`,
            role: "technician",
            username: `tech_${i}`
         });
      }

      for (const mu of mockUsers) {
         const existingUser = await db.select().from(user).where(eq(user.email, mu.email));
         if (existingUser.length === 0) {
            try {
               const newUser = await auth.api.signUpEmail({
                  body: {
                     email: mu.email,
                     password: "MockPassword123!",
                     name: mu.name,
                  }
               });
               await db.update(user)
                  .set({ role: mu.role, username: mu.username })
                  .where(eq(user.id, newUser.user.id));
            } catch (e) {
               console.error(`Failed to seed user ${mu.name}:`, e);
            }
         }
      }

      await ensureAllBetterAuthProfiles();

      return {
         message: "Enterprise Seed complete.",
         totalUsers: 90,
         admin: adminEmail,
         engineers: 40,
         managers: 10,
         technicians: 39,
         orgsCreated: mockOrgs.length
      };
   } catch (caught) {
      const error = asFetchError(caught)
      console.error("Seeding caught stack:", caught);
      return {
         error: "Failed to seed data",
         message: error.message,
         details: error.toString()
      };
   }
});
