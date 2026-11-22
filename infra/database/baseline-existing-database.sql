-- Moves an existing Heimdall database onto the squashed EF Core baseline migration.
--
-- The 52 EF Core migrations up to 20261118194559_AuditLogImmutability were squashed into one baseline,
-- 20261122203353_InitialSchema. A database that already has the old chain applied has the schema the baseline
-- creates (column order and two NOT NULL constraint names aside), so the baseline must not run there (it would
-- fail with "relation already exists"). This script
-- replaces the old chain's rows in the EF history table with the single baseline row; it changes no table,
-- index, trigger or data.
--
-- It refuses (and changes nothing) unless the history's last row is 20261118194559_AuditLogImmutability.
-- A database on an older migration must first be brought to that migration with a commit from before the
-- squash (75f8fb42 has the complete old chain), then baselined with this script. Run it once, as the
-- migration role (ef_admin) or the superuser, before `dotnet ef database update`:
--
--   psql -v ON_ERROR_STOP=1 "<connection>" -f infra/database/baseline-existing-database.sql
--
-- Running it again after it succeeded is a no-op (it finds the baseline row and stops). A new, empty
-- database has no history table and needs no baseline: `dotnet ef database update` creates everything.

BEGIN;

LOCK TABLE public."__EFMigrationsHistory" IN EXCLUSIVE MODE;

DO $$
DECLARE
    last_old constant text := '20261118194559_AuditLogImmutability';
    baseline constant text := '20261122203353_InitialSchema';
    last_row text;
    row_count bigint;
    product text;
BEGIN
    SELECT count(*) INTO row_count FROM public."__EFMigrationsHistory";
    SELECT migration_id, product_version INTO last_row, product
    FROM public."__EFMigrationsHistory" ORDER BY migration_id DESC LIMIT 1;

    IF EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE migration_id = baseline) THEN
        RAISE NOTICE 'Already on the baseline %: nothing to do.', baseline;
        RETURN;
    END IF;
    IF last_row IS DISTINCT FROM last_old THEN
        RAISE EXCEPTION 'Refusing to baseline: the last applied migration is %, expected %. Bring the database to % with a pre-squash commit first (75f8fb42: dotnet ef database update), then run this script again.',
            coalesce(last_row, '(none)'), last_old, last_old;
    END IF;

    DELETE FROM public."__EFMigrationsHistory";
    INSERT INTO public."__EFMigrationsHistory" (migration_id, product_version) VALUES (baseline, product);
    RAISE NOTICE 'Replaced % migration rows (last %) with the baseline %.', row_count, last_old, baseline;
END
$$;

COMMIT;
