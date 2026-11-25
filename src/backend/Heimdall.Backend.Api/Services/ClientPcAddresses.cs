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

    /// <summary>An IP address (<see cref="IpAddressLiteral"/>) or an RFC 1123 host name (letters, digits, hyphens; dots between labels).</summary>
    public static bool IsHostOrAddress(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        if (IpAddressLiteral.IsValid(text)) return true;
        if (text.Length > 253) return false;
        return text.Split('.').All(label =>
            label.Length is > 0 and <= 63
            && label.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-')
            && label[0] != '-' && label[^1] != '-');
    }
}
