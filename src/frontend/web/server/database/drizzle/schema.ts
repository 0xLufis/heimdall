import { relations } from "drizzle-orm";
import { text, timestamp, boolean, index, uniqueIndex, bigint, pgSchema } from "drizzle-orm/pg-core";

/**
 * Defines the 'auth' schema used by Better-Auth for user and session management.
 * This schema is shared with the .NET backend for cross-service authorization.
 */
export const hbSchema = pgSchema("auth");

/**
 * Represents a user in the Better-Auth system.
 * This table is queried by the .NET backend to resolve user identity.
 */
export const user = hbSchema.table("user", {
  id: text("id").primaryKey(),
  name: text("name").notNull(),
  email: text("email").notNull().unique(),
  emailVerified: boolean("email_verified").default(false).notNull(),
  image: text("image"),
  createdAt: timestamp("created_at").defaultNow().notNull(),
  updatedAt: timestamp("updated_at")
    .defaultNow()
    .$onUpdate(() => /* @__PURE__ */ new Date())
    .notNull(),
  role: text("role"),
  username: text("username").unique(),
  // Username plugin: the username as typed (sign-up writes it; without the column sign-up failed).
  displayUsername: text("display_username"),
  banned: boolean("banned"),
  banReason: text("ban_reason"),
  // Better-Auth's admin plugin reads and writes the field `banExpires`. The property used to be
  // called `banExpiresAt`, so a ban's expiry was never stored. The column keeps its name.
  banExpires: timestamp("ban_expires_at"),
  // Explicit per-user permission grants, comma-separated (e.g. "organizations.manage"). Not
  // writable through Better-Auth's own endpoints (input: false); see /api/users/:id/permissions.
  permissions: text("permissions"),
});

/**
 * Represents an active authentication session.
 * Includes the activeOrganizationId which is used for multi-tenant data filtering.
 */
export const session = hbSchema.table(
  "session",
  {
    id: text("id").primaryKey(),
    expiresAt: timestamp("expires_at").notNull(),
    token: text("token").notNull().unique(),
    createdAt: timestamp("created_at").defaultNow().notNull(),
    updatedAt: timestamp("updated_at")
      .$onUpdate(() => /* @__PURE__ */ new Date())
      .notNull(),
    ipAddress: text("ip_address"),
    userAgent: text("user_agent"),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    activeOrganizationId: text("active_organization_id"),
    // Admin plugin: who started an impersonation session (impersonation failed without it).
    impersonatedBy: text("impersonated_by"),
  },
  (table) => [index("session_userId_idx").on(table.userId)],
);

/**
 * Represents a linked external account (OAuth) or local credential.
 */
export const account = hbSchema.table(
  "account",
  {
    id: text("id").primaryKey(),
    accountId: text("account_id").notNull(),
    providerId: text("provider_id").notNull(),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    accessToken: text("access_token"),
    refreshToken: text("refresh_token"),
    idToken: text("id_token"),
    accessTokenExpiresAt: timestamp("access_token_expires_at"),
    refreshTokenExpiresAt: timestamp("refresh_token_expires_at"),
    scope: text("scope"),
    password: text("password"),
    issuer: text("issuer"),
    createdAt: timestamp("created_at").defaultNow().notNull(),
    updatedAt: timestamp("updated_at")
      .$onUpdate(() => /* @__PURE__ */ new Date())
      .notNull(),
  },
  (table) => [index("account_userId_idx").on(table.userId)],
);

export const verification = hbSchema.table(
  "verification",
  {
    id: text("id").primaryKey(),
    identifier: text("identifier").notNull(),
    value: text("value").notNull(),
    expiresAt: timestamp("expires_at").notNull(),
    createdAt: timestamp("created_at").defaultNow().notNull(),
    updatedAt: timestamp("updated_at")
      .defaultNow()
      .$onUpdate(() => /* @__PURE__ */ new Date())
      .notNull(),
  },
  (table) => [index("verification_identifier_idx").on(table.identifier)],
);

export const organization = hbSchema.table("organization", {
  id: text("id").primaryKey(),
  name: text("name").notNull(),
  slug: text("slug").unique(),
  logo: text("logo"),
  createdAt: timestamp("created_at").defaultNow().notNull(),
  metadata: text("metadata"),
});

export const member = hbSchema.table("member", {
  id: text("id").primaryKey(),
  organizationId: text("organization_id")
    .notNull()
    .references(() => organization.id, { onDelete: "cascade" }),
  userId: text("user_id")
    .notNull()
    .references(() => user.id, { onDelete: "cascade" }),
  role: text("role").notNull(),
  createdAt: timestamp("created_at").defaultNow().notNull(),
});

export const invitation = hbSchema.table("invitation", {
  id: text("id").primaryKey(),
  organizationId: text("organization_id")
    .notNull()
    .references(() => organization.id, { onDelete: "cascade" }),
  email: text("email").notNull(),
  role: text("role"),
  status: text("status").notNull(),
  expiresAt: timestamp("expires_at").notNull(),
  // Organization plugin writes it on every invitation (inviting failed without the column).
  createdAt: timestamp("created_at").defaultNow().notNull(),
  inviterId: text("inviter_id")
    .notNull()
    .references(() => user.id, { onDelete: "cascade" }),
  // Sign-up by invitation (server/utils/invitationRules.ts). SHA-256 of the one-time link token:
  // the token itself is shown to the inviter once and never stored. Null on invitations made by the
  // organization plugin itself, which therefore cannot create an account.
  tokenHash: text("token_hash").unique(),
  // Heimdall role (`auth.user.role`) the account is created with; `role` above is the member role
  // inside the organization.
  userRole: text("user_role"),
});

export const userRelations = relations(user, ({ many }) => ({
  sessions: many(session),
  accounts: many(account),
  members: many(member),
}));

export const sessionRelations = relations(session, ({ one }) => ({
  user: one(user, {
    fields: [session.userId],
    references: [user.id],
  }),
}));

export const accountRelations = relations(account, ({ one }) => ({
  user: one(user, {
    fields: [account.userId],
    references: [user.id],
  }),
}));

export const organizationRelations = relations(organization, ({ many }) => ({
  members: many(member),
  invitations: many(invitation),
}));

export const memberRelations = relations(member, ({ one }) => ({
  organization: one(organization, {
    fields: [member.organizationId],
    references: [organization.id],
  }),
  user: one(user, {
    fields: [member.userId],
    references: [user.id],
  }),
}));

export const invitationRelations = relations(invitation, ({ one }) => ({
  organization: one(organization, {
    fields: [invitation.organizationId],
    references: [organization.id],
  }),
  inviter: one(user, {
    fields: [invitation.inviterId],
    references: [user.id],
  }),
}));

/**
 * Audit events captured by Better Auth Studio.
 */
export const authEvents = hbSchema.table(
  "auth_events",
  {
    id: text("id").primaryKey(),
    type: text("type").notNull(),
    timestamp: timestamp("timestamp", { withTimezone: true }).defaultNow().notNull(),
    status: text("status").default("success").notNull(),
    userId: text("user_id"),
    sessionId: text("session_id"),
    organizationId: text("organization_id"),
    metadata: text("metadata"),
    ipAddress: text("ip_address"),
    userAgent: text("user_agent"),
    source: text("source").default("app"),
    displayMessage: text("display_message"),
    displaySeverity: text("display_severity"),
    createdAt: timestamp("created_at", { withTimezone: true }).defaultNow(),
  },
  (table) => [
    index("idx_auth_events_user_id").on(table.userId),
    index("idx_auth_events_type").on(table.type),
    index("idx_auth_events_timestamp").on(table.timestamp),
  ]
);


/**
 * A user's TOTP (authenticator-app) enrollment. One row per user; written only through
 * `server/utils/userMfaStore.ts`.
 *
 * Secrets are AES-256-GCM ciphertext (`server/utils/fieldEncryption.ts`, key from
 * HEIMDALL_ENCRYPTION_KEY) bound to the user id, never clear text. A setup in progress keeps its
 * secret and backup-code digests in the `pending_*` columns until the user proves the authenticator
 * works, so starting a new setup never disturbs an active enrollment.
 */
export const mfaEnrollment = hbSchema.table("mfa_enrollment", {
  userId: text("user_id")
    .primaryKey()
    .references(() => user.id, { onDelete: "cascade" }),
  enabled: boolean("enabled").default(false).notNull(),
  secretEncrypted: text("secret_encrypted"),
  enrolledAt: timestamp("enrolled_at", { withTimezone: true }),
  lastVerifiedAt: timestamp("last_verified_at", { withTimezone: true }),
  // RFC 6238 time step of the last accepted code: a code is accepted once (no replay).
  lastUsedTimeStep: bigint("last_used_time_step", { mode: "number" }),
  pendingSecretEncrypted: text("pending_secret_encrypted"),
  // JSON array of keyed digests of the backup codes shown with the pending setup.
  pendingBackupCodeDigests: text("pending_backup_code_digests"),
  pendingCreatedAt: timestamp("pending_created_at", { withTimezone: true }),
  createdAt: timestamp("created_at", { withTimezone: true }).defaultNow().notNull(),
  updatedAt: timestamp("updated_at", { withTimezone: true })
    .defaultNow()
    .$onUpdate(() => /* @__PURE__ */ new Date())
    .notNull(),
});

/**
 * One-time MFA backup (recovery) codes. Only a keyed digest (HMAC-SHA-256, key derived from
 * HEIMDALL_ENCRYPTION_KEY) is stored, so the codes are shown once - at setup or regeneration.
 */
export const mfaBackupCode = hbSchema.table(
  "mfa_backup_code",
  {
    id: text("id").primaryKey(),
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    codeDigest: text("code_digest").notNull(),
    usedAt: timestamp("used_at", { withTimezone: true }),
    createdAt: timestamp("created_at", { withTimezone: true }).defaultNow().notNull(),
  },
  (table) => [
    index("mfa_backup_code_user_id_idx").on(table.userId),
    uniqueIndex("mfa_backup_code_user_digest_idx").on(table.userId, table.codeDigest),
  ]
);

/**
 * Per-user UI preferences of the web app (BFF only), one JSON document per user and key, e.g.
 * `telemetry-bubble-presets`. Not shared with the backend.
 */
export const userPreference = hbSchema.table(
  "user_preference",
  {
    userId: text("user_id")
      .notNull()
      .references(() => user.id, { onDelete: "cascade" }),
    key: text("key").notNull(),
    value: text("value").notNull(),
    updatedAt: timestamp("updated_at", { withTimezone: true })
      .defaultNow()
      .$onUpdate(() => /* @__PURE__ */ new Date())
      .notNull(),
  },
  (table) => [uniqueIndex("user_preference_user_key_idx").on(table.userId, table.key)]
);
