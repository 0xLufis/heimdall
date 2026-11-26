namespace Heimdall.Backend.Api.Services;

using System;
using System.Linq;
using Heimdall.Contracts.Sanitization;
using Heimdall.Shared.Entities;

/// <summary>
/// Who may set a client PC's network address. The remote-desktop gateway relays to a controller's own IP address or
/// host name by default, so these values decide where a viewer's traffic goes. For a PC with a reporting agent (a
/// machine identifier and at least one report) they come from the agent: only system administrators change them by
/// hand. For an agentless PC they are typed in, and must be an IP address or a host name, nothing else.
/// </summary>
public static class ClientPcAddresses
{
    /// <summary>True when the PC has an agent that reports its addresses.</summary>
    public static bool IsAgentReported(ClientPc pc) => !string.IsNullOrWhiteSpace(pc.MachineIdentifier) && pc.LastOnline != null;

    /// <summary>
    /// An IP address (<see cref="IpAddressLiteral"/>) or an RFC 1123 host name (<see cref="HostNames"/>: letters, digits,
    /// hyphens, dots between labels; no wildcard, no underscore). Surrounding white space is ignored.
    /// </summary>
    public static bool IsHostOrAddress(string? value) => HostNames.IsHostOrAddress(value?.Trim());
}
