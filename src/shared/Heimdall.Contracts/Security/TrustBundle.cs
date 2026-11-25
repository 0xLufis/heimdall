namespace Heimdall.Contracts.Security;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

/// <summary>
/// The agent trust bundle (<c>TrustedCaCertificatesPem</c>) with the source of every CA: the backend writes a
/// <c>Heimdall-Trust-Source: &lt;source&gt;</c> line (RFC 7468 explanatory text, which PEM readers skip) before each
/// certificate, so an agent knows which entries are Heimdall's own CA (<see cref="TrustSources.IsHeimdall"/>) and can
/// require the plugin countersigner and its MQTT broker to be issued by one, not by any CA it trusts (reviews sweep-02 and
/// sweep-08). A certificate without the line (a hand-made or older bundle) counts as <see cref="TrustSources.Imported"/>.
/// The bundle travels in signed configuration commands only.
/// </summary>
public static class TrustBundle
{
    public const string SourceLabel = "Heimdall-Trust-Source";

    /// <summary>The PEM bundle of <paramref name="cas"/>, each certificate preceded by its source line.</summary>
    public static string Format(IEnumerable<TrustedCa> cas)
    {
        var builder = new StringBuilder();
        foreach (var ca in cas)
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(SourceLabel).Append(": ").Append(ca.Source).Append('\n');
            builder.Append(ca.Certificate.ExportCertificatePem().Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>
    /// The certificates of a PEM bundle with their sources (from the line before each certificate; otherwise
    /// <see cref="TrustSources.Imported"/>). Other PEM blocks are ignored; throws <see cref="CryptographicException"/> for a
    /// certificate block that does not decode.
    /// </summary>
    public static List<TrustedCa> Parse(string? pem)
    {
        var result = new List<TrustedCa>();
        if (string.IsNullOrWhiteSpace(pem)) return result;
        string? pendingSource = null;
        StringBuilder? block = null;
        foreach (var rawLine in pem.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = rawLine.Trim();
            if (block != null)
            {
                block.Append(line).Append('\n');
                if (line.StartsWith("-----END CERTIFICATE-----", StringComparison.Ordinal))
                {
                    var collection = new X509Certificate2Collection();
                    collection.ImportFromPem(block.ToString());
                    foreach (var certificate in collection) result.Add(new TrustedCa(certificate, pendingSource ?? TrustSources.Imported));
                    block = null;
                    pendingSource = null;
                }
                continue;
            }
            if (line.StartsWith("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
            {
                block = new StringBuilder().Append(line).Append('\n');
            }
            else if (line.StartsWith(SourceLabel + ":", StringComparison.OrdinalIgnoreCase))
            {
                string source = line[(SourceLabel.Length + 1)..].Trim();
                pendingSource = TrustSources.All.FirstOrDefault(s => string.Equals(s, source, StringComparison.Ordinal)) ?? TrustSources.Imported;
            }
            else if (line.StartsWith("-----", StringComparison.Ordinal))
            {
                // Another PEM block: a source line applies only to the certificate right after it.
                pendingSource = null;
            }
        }
        return result;
    }

    /// <summary>True when the bundle names at least one Heimdall CA (it came from a backend that marks them).</summary>
    public static bool MarksHeimdallCas(IEnumerable<TrustedCa> cas) => cas.Any(c => TrustSources.IsHeimdall(c.Source));

    /// <summary>The same certificates with the same sources (order, line endings and other text do not matter).</summary>
    public static bool SameEntries(string? a, string? b)
    {
        static HashSet<string>? Entries(string? pem)
        {
            if (string.IsNullOrWhiteSpace(pem)) return null;
            try
            {
                var cas = Parse(pem);
                try
                {
                    return cas.Count == 0 ? null : cas.Select(c => c.Certificate.Thumbprint + "|" + c.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
                finally
                {
                    foreach (var ca in cas) ca.Certificate.Dispose();
                }
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        var left = Entries(a);
        var right = Entries(b);
        return left != null && right != null && left.SetEquals(right);
    }
}
