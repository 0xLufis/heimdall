namespace Heimdall.Backend.Api.Services.Plugins;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Heimdall.Contracts.Plugins;

/// <summary>
/// The plugin catalogue (<c>plugin_packages</c>) and pushes. Plugins belong to the organisation that registered them
/// (platform plugins: none). A tenant caller lists, reads and pushes its own and platform plugins, registers new
/// ids for its organisation and replaces or deletes only its own (<c>TenantWriteDeniedException</c> otherwise, 403).
/// </summary>
public interface IPluginService
{
    Task<PluginManifest> RegisterAndSignPluginAsync(PluginManifest manifest, Dictionary<string, string> files, bool sign = true);
    Task<PluginPackageBundle> RegisterSignedPluginAsync(byte[] packageBytes, PluginSignatureEnvelope userSignature, string callerUserId);
    Task<PluginPackageBundle?> GetPluginBundleAsync(string pluginId);
    Task<List<PluginManifest>> ListPluginsAsync();
    /// <summary>
    /// Queues a signed <c>INSTALL_PLUGIN</c> command for the client PC and returns its id; null when the plugin
    /// or the client PC is unknown, outside the caller's organization (a tenant caller: also a PC without an
    /// organization, which only platform administrators target) or has no machine identifier yet, and when the
    /// plugin belongs to an organization other than the PC's (also for platform administrators).
    /// <paramref name="createdBy"/> is recorded on the command (see <c>AgentCommandSummaries.Actor</c>).
    /// </summary>
    Task<Guid?> PushPluginToAgentAsync(string pluginId, Guid clientPcId, string? createdBy = null);

    /// <summary>As <see cref="PushPluginToAgentAsync"/> for every client PC of the machine; the ids of the queued commands (empty: none).</summary>
    Task<IReadOnlyList<Guid>> PushPluginToMachineAsync(string pluginId, Guid machineId, string? createdBy = null);
    /// <summary>False when the plugin is not visible to the caller; a tenant deleting a platform plugin: 403.</summary>
    Task<bool> DeletePluginAsync(string pluginId);
    string GetMasterPublicKeyPem();
    bool VerifyPluginSignature(PluginManifest manifest);
}
