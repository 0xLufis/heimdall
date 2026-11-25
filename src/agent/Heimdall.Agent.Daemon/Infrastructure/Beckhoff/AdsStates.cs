namespace Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

/// <summary>
/// TwinCAT ADS device states (ADSSTATE_*) the telemetry triggers name. Kept apart from the dev-only
/// <c>AdsSimulationServer</c>, which a release build does not contain.
/// </summary>
public static class AdsStates
{
    public const ushort Invalid = 0;
    public const ushort Reset = 2;
    public const ushort Run = 5;
    public const ushort Stop = 6;
    public const ushort Error = 11;
    public const ushort Config = 15;
}
