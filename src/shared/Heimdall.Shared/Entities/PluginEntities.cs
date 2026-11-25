using System.ComponentModel.DataAnnotations;

namespace Heimdall.Shared.Entities;

/// <summary>
/// A registered plugin package (<c>plugin_packages</c>): the complete bundle pushed to agents (manifest, files,
/// signatures) as JSON, with its SHA-256 so a row altered outside Heimdall is refused when it is loaded.
/// </summary>
public class PluginPackageRecord
{
    /// <summary>Sanitised plugin id (primary key; re-registering a plugin replaces it).</summary>
    [MaxLength(128)]
    public string PluginId { get; set; } = string.Empty;

    [MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Version { get; set; } = string.Empty;

    /// <summary>The manifest alone (listing without loading every bundle).</summary>
    public string ManifestJson { get; set; } = "{}";

    /// <summary>The whole <c>PluginPackageBundle</c> as sent in INSTALL_PLUGIN.</summary>
    public string BundleJson { get; set; } = "{}";

    /// <summary>Lower-case hex SHA-256 of the UTF-8 <see cref="BundleJson"/>.</summary>
    [MaxLength(64)]
    public string BundleSha256 { get; set; } = string.Empty;

    /// <summary>Whether the bundle carries the user signature and the server countersignature.</summary>
    public bool IsDoubleSigned { get; set; }

    [MaxLength(255)]
    public string? RegisteredBy { get; set; }

    /// <summary>
    /// Organisation that registered the plugin; null = platform (registered by a platform administrator, and every
    /// row stored before plugins had an owner). Tenants see their own and platform plugins, change only their own,
    /// and an organisation's plugin is installed only on that organisation's client PCs.
    /// </summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
