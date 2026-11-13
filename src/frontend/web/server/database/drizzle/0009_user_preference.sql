-- Per-user UI preferences of the web app (e.g. `telemetry-bubble-presets`), one JSON document per
-- user and key. Idempotent on purpose (like 0006 - 0008). Only the BFF role gets access.
CREATE TABLE IF NOT EXISTS "auth"."user_preference" (
	"user_id" text NOT NULL,
	"key" text NOT NULL,
	"value" text NOT NULL,
	"updated_at" timestamp with time zone DEFAULT now() NOT NULL,
	CONSTRAINT "user_preference_user_id_user_id_fk" FOREIGN KEY ("user_id") REFERENCES "auth"."user"("id") ON DELETE cascade ON UPDATE no action
);
--> statement-breakpoint
CREATE UNIQUE INDEX IF NOT EXISTS "user_preference_user_key_idx" ON "auth"."user_preference" USING btree ("user_id","key");--> statement-breakpoint
DO $$
BEGIN
	IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'nuxt_frontend') THEN
		GRANT SELECT, INSERT, UPDATE, DELETE ON "auth"."user_preference" TO nuxt_frontend;
	END IF;
END $$;
