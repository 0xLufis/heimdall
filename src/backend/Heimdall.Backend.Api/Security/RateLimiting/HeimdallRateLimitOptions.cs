namespace Heimdall.Backend.Api.Security.RateLimiting;

/// <summary>A fixed window: at most <see cref="PermitLimit"/> per <see cref="WindowSeconds"/> for one caller or reporter.</summary>
public sealed class RateLimitWindow
{
    public int PermitLimit { get; set; }
    public int WindowSeconds { get; set; } = 60;

    public RateLimitWindow() { }

    public RateLimitWindow(int permitLimit, int windowSeconds)
    {
        PermitLimit = permitLimit;
        WindowSeconds = windowSeconds;
    }

    /// <summary>The limit as usable numbers (at least one permit, at least one second).</summary>
    public (int Permits, TimeSpan Window) Effective() => (Math.Max(1, PermitLimit), TimeSpan.FromSeconds(Math.Max(1, WindowSeconds)));
}

/// <summary>Limits per reporter (one device, workstation or station) on the ingestion paths.</summary>
public sealed class ReporterRateLimits
{
    /// <summary>MQTT messages of one device (all channels): 2000 per 10 s, i.e. 200 a second sustained.</summary>
    public RateLimitWindow Mqtt { get; set; } = new(2000, 10);
    /// <summary>Agent crash reports of one machine identifier.</summary>
    public RateLimitWindow CrashReport { get; set; } = new(30, 60);
    /// <summary>Recipe / configuration change events of one machine identifier.</summary>
    public RateLimitWindow RecipeChange { get; set; } = new(120, 60);
    /// <summary>Tickets a kiosk workstation raises.</summary>
    public RateLimitWindow KioskTicket { get; set; } = new(30, 60);
    /// <summary>Machine-raised tickets for one station.</summary>
    public RateLimitWindow MachineTicket { get; set; } = new(60, 60);
    /// <summary>
    /// Refused kiosk lookups of one client address: station lookups (unknown workstation, invalid certificate, station
    /// not bound) and workstation-identity lookups (unknown client PC, certificate invalid or not mapped). Past it the
    /// address reads 429 instead of the refusal, so changing the claimed workstation or the station key does not give
    /// one address more attempts.
    /// </summary>
    public RateLimitWindow KioskStationMiss { get; set; } = new(60, 60);
    /// <summary>Workstation-identity lookups of one kiosk (its client PC id or certificate); a kiosk's BFF asks about once a minute.</summary>
    public RateLimitWindow KioskIdentity { get; set; } = new(30, 60);

    public RateLimitWindow For(string category) => category switch
    {
        ReporterCategories.Mqtt => Mqtt,
        ReporterCategories.CrashReport => CrashReport,
        ReporterCategories.RecipeChange => RecipeChange,
        ReporterCategories.KioskTicket => KioskTicket,
        ReporterCategories.MachineTicket => MachineTicket,
        ReporterCategories.KioskStationMiss => KioskStationMiss,
        ReporterCategories.KioskIdentity => KioskIdentity,
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown reporter category.")
    };
}

/// <summary>Names of the reporter limits (<see cref="ReporterRateLimits"/>), also the scope shown to operators.</summary>
public static class ReporterCategories
{
    public const string Mqtt = "mqtt";
    public const string CrashReport = "crash-report";
    public const string RecipeChange = "recipe-change";
    public const string KioskTicket = "kiosk-ticket";
    public const string MachineTicket = "machine-ticket";
    public const string KioskStationMiss = "kiosk-station-miss";
    public const string KioskIdentity = "kiosk-identity";
}

/// <summary>
/// Rate limits of the backend (configuration section <c>RateLimiting</c>). HTTP limits are per caller: the signed-in
/// user, else the agent (its machine identifier, else its address), else the kiosk the BFF forwards, else the client
/// address. Reporter limits are per device / workstation / station on the ingestion paths. The defaults are far above
/// what agents, kiosks and the fleet simulator send.
/// </summary>
public sealed class HeimdallRateLimitOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>False switches every limit off (the test host does this).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Endpoints without a user session: CRL / OCSP / trust bundle, webhooks, the kiosk station view.</summary>
    public RateLimitWindow Anonymous { get; set; } = new(300, 60);

    /// <summary>Credential and enrolment routes: certificate issue / generate, automation API keys, session eviction.</summary>
    public RateLimitWindow Auth { get; set; } = new(60, 60);

    /// <summary>
    /// <c>pki/workstation-identity</c> calls the BFF relays with its service key, per caller: the forwarded client address,
    /// as the request names no kiosk (the certificate or client PC id is in the body). Sized for many kiosks behind one
    /// address (an OT NAT, a plant proxy), each of which asks about once a minute; one kiosk is held to
    /// <see cref="ReporterRateLimits.KioskIdentity"/> and refused lookups of an address to
    /// <see cref="ReporterRateLimits.KioskStationMiss"/>. Callers without the service key get <see cref="Auth"/>.
    /// </summary>
    public RateLimitWindow WorkstationIdentity { get; set; } = new(1200, 60);

    /// <summary>HTTP report endpoints for an identified caller (agent, kiosk, user); unidentified callers get <see cref="Anonymous"/>.</summary>
    public RateLimitWindow Reports { get; set; } = new(600, 60);

    public ReporterRateLimits Reporters { get; set; } = new();

    /// <summary>A throttled caller or reporter is logged once, then summarised at most this often.</summary>
    public int LogIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Addresses or CIDR ranges of reverse proxies (the BFF host, a load balancer) whose <c>X-Forwarded-For</c> is
    /// believed when deriving the client address. Empty: the socket address is the client. The BFF must be listed:
    /// only then are the kiosk calls it relays without naming a kiosk counted per client address (otherwise they are
    /// not limited at the HTTP level). Never a default in code: a range that is not only proxies lets clients choose
    /// their own bucket.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = new();
}
