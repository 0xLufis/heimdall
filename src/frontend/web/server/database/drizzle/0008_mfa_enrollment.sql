-- MFA (TOTP) enrollments, previously kept in Nitro memory and lost on every restart.
--   mfa_enrollment   one row per user; secrets are AES-256-GCM ciphertext (HEIMDALL_ENCRYPTION_KEY)
--   mfa_backup_code  one-time recovery codes, stored as keyed digests only
-- Idempotent on purpose (like 0006 / 0007). Only the BFF role gets access: the backend never reads
-- MFA secrets.
CREATE TABLE IF NOT EXISTS "auth"."mfa_enrollment" (
	"user_id" text PRIMARY KEY NOT NULL,
	"enabled" boolean DEFAULT false NOT NULL,
	"secret_encrypted" text,
	"enrolled_at" timestamp with time zone,
	"last_verified_at" timestamp with time zone,
	"last_used_time_step" bigint,
	"pending_secret_encrypted" text,
	"pending_backup_code_digests" text,
	"pending_created_at" timestamp with time zone,
	"created_at" timestamp with time zone DEFAULT now() NOT NULL,
	"updated_at" timestamp with time zone DEFAULT now() NOT NULL,
	CONSTRAINT "mfa_enrollment_user_id_user_id_fk" FOREIGN KEY ("user_id") REFERENCES "auth"."user"("id") ON DELETE cascade ON UPDATE no action
);
--> statement-breakpoint
CREATE TABLE IF NOT EXISTS "auth"."mfa_backup_code" (
	"id" text PRIMARY KEY NOT NULL,
	"user_id" text NOT NULL,
	"code_digest" text NOT NULL,
	"used_at" timestamp with time zone,
	"created_at" timestamp with time zone DEFAULT now() NOT NULL,
	CONSTRAINT "mfa_backup_code_user_id_user_id_fk" FOREIGN KEY ("user_id") REFERENCES "auth"."user"("id") ON DELETE cascade ON UPDATE no action
);
--> statement-breakpoint
CREATE INDEX IF NOT EXISTS "mfa_backup_code_user_id_idx" ON "auth"."mfa_backup_code" USING btree ("user_id");--> statement-breakpoint
CREATE UNIQUE INDEX IF NOT EXISTS "mfa_backup_code_user_digest_idx" ON "auth"."mfa_backup_code" USING btree ("user_id","code_digest");--> statement-breakpoint
DO $$
BEGIN
	IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'nuxt_frontend') THEN
		GRANT SELECT, INSERT, UPDATE, DELETE ON "auth"."mfa_enrollment", "auth"."mfa_backup_code" TO nuxt_frontend;
	END IF;
END $$;
