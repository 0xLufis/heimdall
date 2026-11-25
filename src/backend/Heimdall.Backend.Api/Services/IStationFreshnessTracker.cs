using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Heimdall.Backend.Api.Services;

/// <summary>Per-station arrival times and learned sample intervals.</summary>
public interface IStationFreshnessTracker
{
    /// <summary>Records that a PLC block of <paramref name="stationId"/> arrived at <paramref name="at"/>. No I/O.</summary>
    void RecordArrival(Guid stationId, DateTimeOffset at);

    /// <summary>The station's arrivals; null when this instance has not seen it.</summary>
    StationArrivals? Get(Guid stationId);
}
