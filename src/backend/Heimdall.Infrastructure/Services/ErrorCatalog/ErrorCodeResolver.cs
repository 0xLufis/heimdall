namespace Heimdall.Infrastructure.Services.ErrorCatalog;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// What a client (PLC via agent/gateway, kiosk, BFF, Lua, API) reported about an error. Every part is optional:
/// legacy PLCs send only the free-form <see cref="RawCode"/> (<c>alarmCode</c>), which is read as a number when it
/// is one (<c>4012</c>, <c>0x0FAC</c>) and as a symbolic name otherwise.
/// </summary>
public sealed record ErrorReference(string? RawCode, int? Number, string? Name, int? CatalogRevision, int? ErrorVersion)
{
    public const int MaxNameLength = 128;

    public bool IsEmpty => Number == null && string.IsNullOrEmpty(Name);

    /// <summary>Builds a reference from the raw code and the explicit fields; explicit fields win over the parsed raw code.</summary>
    public static ErrorReference From(string? rawCode, int? number = null, string? name = null, int? catalogRevision = null, int? errorVersion = null)
    {
        var raw = string.IsNullOrWhiteSpace(rawCode) ? null : rawCode.Trim();
        var parsedNumber = raw != null && TryParseNumber(raw, out var n) ? n : (int?)null;
        var cleanName = NormalizeName(name) ?? (raw != null && parsedNumber == null ? NormalizeName(raw) : null);
        return new ErrorReference(raw, number ?? parsedNumber, cleanName,
            catalogRevision is > 0 ? catalogRevision : null, errorVersion is > 0 ? errorVersion : null);
    }

    /// <summary>Upper-case, trimmed, at most <see cref="MaxNameLength"/> characters (template codes are stored upper-case).</summary>
    public static string? NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim().ToUpperInvariant();
        return Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(n, MaxNameLength);
    }

    public static bool TryParseNumber(string text, out int value)
    {
        var t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(t[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        return int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>The name with <c>-</c> read as <c>_</c>: PLC enum names cannot contain dashes (<c>E_MOT_01</c> finds <c>E-MOT-01</c>).</summary>
    internal string? LooseName => Name?.Replace('-', '_');
}

/// <summary>The outcome of resolving an <see cref="ErrorReference"/>.</summary>
public sealed record ErrorResolution(string Kind, Guid? DefinitionId, int? Version, int? CatalogRevision, TicketErrorTemplateVersion? Snapshot)
{
    public static ErrorResolution Unresolved(int? catalogRevision) => new(ErrorResolutionKinds.Unresolved, null, null, catalogRevision, null);
}

/// <summary>
/// Resolves a reported error code to the error definition version it meant. Catalogs searched: the ticket's
/// organization, then the shared catalog. Rules, first hit wins:
/// <list type="number">
/// <item>the client stated a catalog revision: the definitions as they were at that revision (a PLC with old firmware
/// and old numbering gets the definition its number meant then, even after renumbering);</item>
/// <item>the current definitions, by name and number, name, then number;</item>
/// <item>history: any earlier version whose name or number matches (renamed, renumbered or deleted since), the most recent first;</item>
/// <item>otherwise <see cref="ErrorResolutionKinds.Unresolved"/>: the ticket is still opened, with the raw code.</item>
/// </list>
/// A stated error version replaces the resolved version when that version of the same definition carries the reported name or number.
/// </summary>
public static class ErrorCodeResolver
{
    public static async Task<ErrorResolution> ResolveAsync(AppDbContext db, string? organizationId, ErrorReference reference,
        CancellationToken cancellationToken = default)
    {
        var catalogs = organizationId != null ? new[] { organizationId, null } : new string?[] { null };
        var primaryRevision = await ErrorCatalogVersioning.CurrentRevisionAsync(db, catalogs[0], cancellationToken);
        if (reference.IsEmpty) return ErrorResolution.Unresolved(primaryRevision);

        ErrorResolution? result = null;
        if (reference.CatalogRevision is int stated)
        {
            var hit = await AtRevisionAsync(db, catalogs[0], stated, reference, cancellationToken);
            if (hit != null) result = new ErrorResolution(ErrorResolutionKinds.CatalogRevision, hit.TemplateId, hit.Version, stated, hit);
        }
        if (result == null)
        {
            foreach (var catalog in catalogs)
            {
                var hit = await CurrentAsync(db, catalog, reference, cancellationToken);
                if (hit == null) continue;
                var revision = catalog == catalogs[0] ? primaryRevision : await ErrorCatalogVersioning.CurrentRevisionAsync(db, catalog, cancellationToken);
                result = new ErrorResolution(ErrorResolutionKinds.Current, hit.Value.Template.Id, hit.Value.Template.CurrentVersion, revision, hit.Value.Snapshot);
                break;
            }
        }
        if (result == null)
        {
            foreach (var catalog in catalogs)
            {
                var hit = await HistoryAsync(db, catalog, reference, cancellationToken);
                if (hit == null) continue;
                result = new ErrorResolution(ErrorResolutionKinds.History, hit.TemplateId, hit.Version, hit.CatalogRevision, hit);
                break;
            }
        }
        if (result == null) return ErrorResolution.Unresolved(primaryRevision);

        if (reference.ErrorVersion is int statedVersion && statedVersion != result.Version && result.DefinitionId is Guid definitionId)
        {
            var exact = await db.TicketErrorTemplateVersions.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(v => v.TemplateId == definitionId && v.Version == statedVersion && !v.IsRetired, cancellationToken);
            if (exact != null && Matches(exact.ErrorCode, exact.NumericCode, reference))
                result = result with { Version = exact.Version, Snapshot = exact };
        }
        return result;
    }

    /// <summary>
    /// Resolves the ticket's reported code and stores the outcome on it (server-owned fields are reset first, so a
    /// request body cannot choose them). A ticket without any code gets no resolution. An empty <c>AlarmCode</c> is
    /// filled with the resolved name (or the reported number) so lists and search keep showing a code.
    /// </summary>
    public static async Task ApplyAsync(AppDbContext db, MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        ticket.ErrorDefinitionId = null;
        ticket.ErrorDefinitionVersion = null;
        ticket.ErrorCatalogRevision = null;
        ticket.ErrorResolution = null;
        ticket.ErrorDefinition = null;
        ticket.ReportedErrorName = ErrorReference.NormalizeName(ticket.ReportedErrorName);

        var reference = ErrorReference.From(ticket.AlarmCode, ticket.ReportedErrorNumber, ticket.ReportedErrorName,
            ticket.ReportedCatalogRevision, ticket.ReportedErrorVersion);
        if (reference.IsEmpty) return;

        var result = await ResolveAsync(db, ticket.OrganizationId, reference, cancellationToken);
        ticket.ErrorResolution = result.Kind;
        ticket.ErrorDefinitionId = result.DefinitionId;
        ticket.ErrorDefinitionVersion = result.Version;
        ticket.ErrorCatalogRevision = result.CatalogRevision;
        ticket.ErrorDefinition = result.Snapshot;
        if (string.IsNullOrWhiteSpace(ticket.AlarmCode))
        {
            ticket.AlarmCode = result.Snapshot?.ErrorCode ?? reference.Name ?? reference.Number?.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Loads the stored definition version a ticket resolved to into <see cref="MaintenanceTicket.ErrorDefinition"/>.</summary>
    public static async Task AttachSnapshotAsync(AppDbContext db, MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        if (ticket.ErrorDefinitionId is not Guid id || ticket.ErrorDefinitionVersion is not int version) return;
        ticket.ErrorDefinition = await db.TicketErrorTemplateVersions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(v => v.TemplateId == id && v.Version == version, cancellationToken);
    }

    private static bool NameMatches(string code, ErrorReference r) =>
        r.Name != null && (code == r.Name || code.Replace('-', '_') == r.LooseName);

    private static bool Matches(string code, int? number, ErrorReference r) =>
        NameMatches(code, r) || (r.Number != null && number == r.Number);

    /// <summary>Name and number, then name, then number; among equals the most recent.</summary>
    private static T? Pick<T>(IEnumerable<T> candidates, Func<T, string> code, Func<T, int?> number, Func<T, int> recency, ErrorReference r)
        where T : class
    {
        var list = candidates.OrderByDescending(recency).ToList();
        return list.FirstOrDefault(c => r.Name != null && r.Number != null && NameMatches(code(c), r) && number(c) == r.Number)
               ?? list.FirstOrDefault(c => NameMatches(code(c), r))
               ?? list.FirstOrDefault(c => r.Number != null && number(c) == r.Number);
    }

    private static IQueryable<TicketErrorTemplateVersion> VersionsMatching(AppDbContext db, string? catalog, ErrorReference r)
    {
        var name = r.Name;
        var loose = r.LooseName;
        var number = r.Number;
        return db.TicketErrorTemplateVersions.IgnoreQueryFilters().AsNoTracking()
            .Where(v => v.OrganizationId == catalog)
            .Where(v => (name != null && (v.ErrorCode == name || v.ErrorCode.Replace("-", "_") == loose)) || (number != null && v.NumericCode == number));
    }

    private static async Task<(TicketErrorTemplate Template, TicketErrorTemplateVersion? Snapshot)?> CurrentAsync(
        AppDbContext db, string? catalog, ErrorReference r, CancellationToken cancellationToken)
    {
        var name = r.Name;
        var loose = r.LooseName;
        var number = r.Number;
        var candidates = await db.TicketErrorTemplates.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.OrganizationId == catalog)
            .Where(t => (name != null && (t.ErrorCode == name || t.ErrorCode.Replace("-", "_") == loose)) || (number != null && t.NumericCode == number))
            .ToListAsync(cancellationToken);
        var template = Pick(candidates, t => t.ErrorCode, t => t.NumericCode, t => t.CurrentVersion, r);
        if (template == null) return null;
        var snapshot = await db.TicketErrorTemplateVersions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(v => v.TemplateId == template.Id && v.Version == template.CurrentVersion, cancellationToken);
        return (template, snapshot);
    }

    private static async Task<TicketErrorTemplateVersion?> AtRevisionAsync(AppDbContext db, string? catalog, int revision, ErrorReference r,
        CancellationToken cancellationToken)
    {
        var candidates = await VersionsMatching(db, catalog, r).Where(v => v.CatalogRevision <= revision).ToListAsync(cancellationToken);
        if (candidates.Count == 0) return null;
        var ids = candidates.Select(v => v.TemplateId).Distinct().ToList();
        // The version of each candidate definition in force at the revision.
        var inForce = (await db.TicketErrorTemplateVersions.IgnoreQueryFilters().AsNoTracking()
                .Where(v => ids.Contains(v.TemplateId) && v.CatalogRevision <= revision).ToListAsync(cancellationToken))
            .GroupBy(v => v.TemplateId)
            .Select(g => g.OrderByDescending(v => v.Version).First())
            .Where(v => !v.IsRetired)
            .ToList();
        return Pick(inForce.Where(v => Matches(v.ErrorCode, v.NumericCode, r)), v => v.ErrorCode, v => v.NumericCode, v => v.CatalogRevision, r);
    }

    private static async Task<TicketErrorTemplateVersion?> HistoryAsync(AppDbContext db, string? catalog, ErrorReference r,
        CancellationToken cancellationToken)
    {
        var candidates = await VersionsMatching(db, catalog, r).Where(v => !v.IsRetired).ToListAsync(cancellationToken);
        return Pick(candidates, v => v.ErrorCode, v => v.NumericCode, v => v.CatalogRevision, r);
    }
}
