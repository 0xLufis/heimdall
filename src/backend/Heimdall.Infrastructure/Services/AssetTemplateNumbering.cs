using System.Globalization;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Heimdall.Infrastructure.Services;

/// <inheritdoc cref="IAssetTemplateNumbering"/>
public sealed class AssetTemplateNumbering : IAssetTemplateNumbering
{
    /// <summary>Pattern of a template without one.</summary>
    public const string DefaultPattern = "AST-{number}";

    /// <summary>Digits <c>{number}</c> is zero-padded to.</summary>
    private const string NumberFormat = "D4";

    private readonly AppDbContext _db;

    public AssetTemplateNumbering(AppDbContext db) => _db = db;

    /// <summary>Formats an identifier: <c>IPC-{number}</c> with 42 is <c>IPC-0042</c>; <c>{uuid}</c> gets a new GUID.</summary>
    public static string Format(string? pattern, int counter) =>
        (string.IsNullOrWhiteSpace(pattern) ? DefaultPattern : pattern)
            .Replace("{number}", counter.ToString(NumberFormat, CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{uuid}", Guid.NewGuid().ToString(), StringComparison.Ordinal);

    public async Task<InventoryAssetTemplate?> FindAsync(string keyOrId, CancellationToken cancellationToken = default)
    {
        var templates = _db.InventoryAssetTemplates.AsNoTracking();
        var key = keyOrId.Trim();
        if (Guid.TryParse(key, out var id) && await templates.FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is { } byId) return byId;
        return await templates.Where(t => t.Key == key).OrderBy(t => t.OrganizationId == null).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<AssetTemplateIdentifier?> ReserveAsync(Guid templateId, CancellationToken cancellationToken = default)
    {
        if (_db.Database.IsRelational())
        {
            var entity = _db.Model.FindEntityType(typeof(InventoryAssetTemplate))!;
            var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            string Column(string property) => entity.FindProperty(property)!.GetColumnName(table)!;
            var qualified = table.Schema == null ? $"\"{table.Name}\"" : $"\"{table.Schema}\".\"{table.Name}\"";
            var counterColumn = Column(nameof(InventoryAssetTemplate.SequentialCounter));
            // {0} = id, {1} = now: EF Core turns the placeholders into parameters.
            var sql = $"UPDATE {qualified} SET \"{counterColumn}\" = \"{counterColumn}\" + 1, \"{Column(nameof(InventoryAssetTemplate.UpdatedAt))}\" = {{1}} " +
                      $"WHERE \"{Column(nameof(InventoryAssetTemplate.Id))}\" = {{0}} " +
                      $"RETURNING \"{counterColumn}\" AS \"Counter\", \"{Column(nameof(InventoryAssetTemplate.IdentifierPattern))}\" AS \"Pattern\"";
            var rows = await _db.Database.SqlQueryRaw<ReservedRow>(sql, templateId, DateTimeOffset.UtcNow).ToListAsync(cancellationToken);
            return rows.Count == 0 ? null : new AssetTemplateIdentifier(Format(rows[0].Pattern, rows[0].Counter), rows[0].Counter);
        }

        // In-memory provider (tests): no concurrent writers across contexts to guard against.
        var tracked = await _db.InventoryAssetTemplates.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == templateId, cancellationToken);
        if (tracked == null) return null;
        tracked.SequentialCounter++;
        tracked.UpdatedAt = DateTimeOffset.UtcNow;
        return new AssetTemplateIdentifier(Format(tracked.IdentifierPattern, tracked.SequentialCounter), tracked.SequentialCounter);
    }

    /// <summary>Row of the reservation's <c>RETURNING</c> clause.</summary>
    internal sealed class ReservedRow
    {
        public int Counter { get; set; }
        public string Pattern { get; set; } = string.Empty;
    }
}
