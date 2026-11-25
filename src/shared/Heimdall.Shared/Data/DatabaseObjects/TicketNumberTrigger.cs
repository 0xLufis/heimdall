namespace Heimdall.Shared.Data.DatabaseObjects;

/// <summary>
/// <c>backend.assign_ticket_number()</c> and the BEFORE INSERT trigger <c>trg_maintenance_tickets_ticket_number</c>:
/// a safety net for ticket inserts that bypass EF (seed scripts, SQL). The backend numbers tickets itself
/// (<see cref="TicketNumberAllocator"/>, same <c>ticket_number_counters</c> rows); the trigger only fills a missing
/// <c>ticket_number</c>, in the <see cref="Entities.TicketNumbers"/> format.
///
/// Not part of the EF model (EF has no notion of functions or triggers), so the migration creates it with raw SQL.
/// </summary>
public static class TicketNumberTrigger
{
    /// <summary>Creates (or replaces) the function and the trigger.</summary>
    public const string CreateSql = @"
CREATE OR REPLACE FUNCTION backend.assign_ticket_number() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE next_number bigint;
BEGIN
    IF NEW.ticket_number IS NULL THEN
        INSERT INTO backend.ticket_number_counters (organization_key, last_number)
        VALUES (coalesce(NEW.organization_id, ''), 1)
        ON CONFLICT (organization_key) DO UPDATE SET last_number = backend.ticket_number_counters.last_number + 1
        RETURNING last_number INTO next_number;
        NEW.ticket_number := 'TKT-' || CASE WHEN next_number < 1000000 THEN lpad(next_number::text, 6, '0') ELSE next_number::text END;
    END IF;
    RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS trg_maintenance_tickets_ticket_number ON backend.maintenance_tickets;
CREATE TRIGGER trg_maintenance_tickets_ticket_number BEFORE INSERT ON backend.maintenance_tickets
FOR EACH ROW EXECUTE FUNCTION backend.assign_ticket_number();";

    /// <summary>Removes <see cref="CreateSql"/>.</summary>
    public const string DropSql = @"
DROP TRIGGER IF EXISTS trg_maintenance_tickets_ticket_number ON backend.maintenance_tickets;
DROP FUNCTION IF EXISTS backend.assign_ticket_number();";
}
