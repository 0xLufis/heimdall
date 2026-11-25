namespace Heimdall.Contracts.Caching;

/// <summary>
/// Strongly-typed cache namespaces and keys for Redis and in-memory caching across Heimdall.
/// A key is stored as <c>{namespace}@{generation}:{key}</c> (<c>ICacheService.NamespacedKeyAsync</c>);
/// results of tenant-filtered queries additionally carry the caller's tenant scope. Invalidating a
/// namespace starts a new generation, which drops every tenant's entries at once.
/// </summary>
public static class CacheKeyFactory
{
    /// <summary>Maintenance ticket lists (tenant-filtered).</summary>
    public static class Tickets
    {
        public const string Namespace = "tickets";

        /// <summary>Ticket list, optionally filtered by status.</summary>
        public static string List(string? status = null) => $"list:{status?.ToLowerInvariant() ?? "all"}";
    }

    /// <summary>Dashboard aggregates (tenant-filtered).</summary>
    public static class Dashboard
    {
        public const string Namespace = "dashboard";
        public const string Metrics = "metrics";
    }

    /// <summary>Inventory, client PC and catalogue lists.</summary>
    public static class Inventory
    {
        public const string Namespace = "inventory";
        public const string Tree = "tree";
        public const string Machines = "machines";
        public const string Teams = "teams";
        public const string Manufacturers = "manufacturers";
        public const string Suppliers = "suppliers";
        public const string ClientPcs = "client_pcs";
        public const string ClientPcSummaries = "client_pc_summaries";
        public const string MetadataKeys = "metadata_keys";
        public const string Parts = "parts";
        public const string Stock = "stock";

        public static string Item(System.Guid id) => $"item:{id:D}";
        public static string Filter(string signature) => $"filter:{signature}";
    }
}
