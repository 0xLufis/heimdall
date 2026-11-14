namespace App.Infrastructure.Services.ErrorCatalog;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Automatic versioning of the error catalog. Callers change <see cref="TicketErrorTemplate"/> rows as before and,
/// before <c>SaveChanges</c>, hand the touched and deleted definitions to <see cref="RecordAsync"/>: every definition
/// whose content hash differs from its latest version gets the next immutable <see cref="TicketErrorTemplateVersion"/>
/// (change kinds: renumbered, renamed, content), deleted ones get a retired tombstone, and if anything changed the
/// catalog gets exactly one new <see cref="ErrorCatalogRevision"/>. An unchanged import writes nothing.
/// </summary>
public static class ErrorCatalogVersioning
{
    /// <summary>Catalog key of an organization (the empty string: the shared catalog).</summary>
    public static string KeyOf(string? organizationId) => organizationId ?? string.Empty;

    /// <summary>The catalog's current revision (0: nothing recorded yet).</summary>
    public static async Task<int> CurrentRevisionAsync(AppDbContext db, string? organizationId, CancellationToken cancellationToken = default)
    {
        var key = KeyOf(organizationId);
        return await db.ErrorCatalogRevisions.IgnoreQueryFilters().Where(r => r.OrganizationKey == key)
            .MaxAsync(r => (int?)r.Revision, cancellationToken) ?? 0;
    }

    /// <summary>
    /// Records new versions for the definitions of one catalog (<paramref name="organizationId"/>) that changed.
    /// Call it after applying the edits and before saving; it adds rows to <paramref name="db"/> and updates
    /// <see cref="TicketErrorTemplate.CurrentVersion"/> / <see cref="TicketErrorTemplate.ContentHash"/>.
    /// Returns the new catalog revision, or null when nothing changed.
    /// </summary>
    public static async Task<ErrorCatalogRevision?> RecordAsync(
        AppDbContext db,
        string? organizationId,
        IReadOnlyCollection<TicketErrorTemplate> touched,
        IReadOnlyCollection<TicketErrorTemplate> retired,
        string? actor,
        string source,
        CancellationToken cancellationToken = default)
    {
        var ids = touched.Select(t => t.Id).Concat(retired.Select(t => t.Id)).Distinct().ToList();
        if (ids.Count == 0) return null;

        var latest = (await db.TicketErrorTemplateVersions.IgnoreQueryFilters().AsNoTracking()
                .Where(v => ids.Contains(v.TemplateId)).ToListAsync(cancellationToken))
            .GroupBy(v => v.TemplateId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.Version).First());

        var now = DateTimeOffset.UtcNow;
        var pending = new List<(TicketErrorTemplate Template, TicketErrorTemplateVersion Version, string Hash)>();

        foreach (var template in touched.Where(t => !retired.Contains(t)))
        {
            var content = ErrorDefinitionContent.From(template);
            var hash = content.Hash();
            latest.TryGetValue(template.Id, out var previous);
            string kind;
            if (previous == null)
            {
                kind = ErrorDefinitionChangeKinds.Created;
            }
            else
            {
                var previousContent = ErrorDefinitionContent.FromJson(previous.ContentJson);
                if (!previous.IsRetired && previousContent.Hash() == hash)
                {
                    // Unchanged: keep the head in sync (rows migrated without a hash), no new version.
                    template.CurrentVersion = previous.Version;
                    template.ContentHash = hash;
                    continue;
                }
                kind = ChangeKindOf(previousContent, content, previous.IsRetired);
            }
            pending.Add((template, Snapshot(template, content, hash, (previous?.Version ?? 0) + 1, kind, false, actor, now), hash));
        }

        foreach (var template in retired)
        {
            latest.TryGetValue(template.Id, out var previous);
            if (previous?.IsRetired == true) continue;
            var content = previous != null ? ErrorDefinitionContent.FromJson(previous.ContentJson) : ErrorDefinitionContent.From(template);
            pending.Add((template, Snapshot(template, content, content.Hash(), (previous?.Version ?? 0) + 1,
                ErrorDefinitionChangeKinds.Retired, true, actor, now), content.Hash()));
        }

        if (pending.Count == 0) return null;

        var revision = new ErrorCatalogRevision
        {
            OrganizationKey = KeyOf(organizationId),
            Revision = await CurrentRevisionAsync(db, organizationId, cancellationToken) + 1,
            ChangedDefinitions = pending.Count,
            Source = source,
            CreatedBy = actor,
            CreatedAt = now
        };
        db.ErrorCatalogRevisions.Add(revision);
        foreach (var (template, version, hash) in pending)
        {
            version.CatalogRevision = revision.Revision;
            db.TicketErrorTemplateVersions.Add(version);
            template.CurrentVersion = version.Version;
            template.ContentHash = hash;
        }
        return revision;
    }

    private static TicketErrorTemplateVersion Snapshot(TicketErrorTemplate template, ErrorDefinitionContent content, string hash,
        int version, string kind, bool retired, string? actor, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        TemplateId = template.Id,
        OrganizationId = template.OrganizationId,
        Version = version,
        ErrorCode = content.ErrorCode,
        NumericCode = content.NumericCode,
        Category = content.Category,
        ErrorGroup = content.ErrorGroup,
        ShortDescription = content.ShortDescription,
        ContentJson = content.ToCanonicalJson(),
        ContentHash = hash,
        ChangeKind = kind,
        IsRetired = retired,
        ValidFrom = now,
        CreatedBy = actor
    };

    /// <summary>Renumbered / Renamed / Content (comma-separated, in that order) between two contents.</summary>
    public static string ChangeKindOf(ErrorDefinitionContent before, ErrorDefinitionContent after, bool revived = false)
    {
        var kinds = new List<string>();
        if (revived) kinds.Add(ErrorDefinitionChangeKinds.Created);
        if (before.NumericCode != after.NumericCode) kinds.Add(ErrorDefinitionChangeKinds.Renumbered);
        if (!string.Equals(before.ErrorCode, after.ErrorCode, StringComparison.Ordinal)) kinds.Add(ErrorDefinitionChangeKinds.Renamed);
        var restBefore = before with { NumericCode = null, ErrorCode = string.Empty };
        var restAfter = after with { NumericCode = null, ErrorCode = string.Empty };
        if (restBefore.Hash() != restAfter.Hash()) kinds.Add(ErrorDefinitionChangeKinds.Content);
        return kinds.Count == 0 ? ErrorDefinitionChangeKinds.Content : string.Join(',', kinds);
    }

    /// <summary>
    /// Current definitions of the catalog that share a numeric code (the code must identify one definition).
    /// Includes added and modified rows tracked by <paramref name="db"/> but not yet saved.
    /// </summary>
    public static async Task<List<string>> NumericCodeConflictsAsync(AppDbContext db, string? organizationId, CancellationToken cancellationToken = default)
    {
        // Every row of the catalog: tracked rows come back as their (possibly edited) tracked instances, so the
        // numeric code is filtered in memory, on the values about to be saved.
        var stored = await db.TicketErrorTemplates.IgnoreQueryFilters()
            .Where(t => t.OrganizationId == organizationId).ToListAsync(cancellationToken);
        var live = stored
            .Concat(db.ChangeTracker.Entries<TicketErrorTemplate>().Where(e => e.State == EntityState.Added).Select(e => e.Entity))
            .Where(t => t.OrganizationId == organizationId && t.NumericCode != null)
            .Where(t => db.Entry(t).State != EntityState.Deleted)
            .DistinctBy(t => t.Id);
        return live.GroupBy(t => t.NumericCode!.Value).Where(g => g.Count() > 1)
            .Select(g => $"numeric code {g.Key} is used by {string.Join(", ", g.Select(t => t.ErrorCode).OrderBy(c => c))}")
            .ToList();
    }
}
