using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Heimdall.Backend.Api.Services;

/// <summary>Station arrivals as all backend instances together saw them.</summary>
public interface IStationFreshnessView
{
    /// <summary>
    /// This instance's arrivals merged with the shared ones: the newest arrival time, and the
    /// sample interval learned from more gaps. Null when nobody saw the station.
    /// </summary>
    Task<StationArrivals?> GetAsync(Guid stationId, CancellationToken cancellationToken = default);

    /// <summary><see cref="GetAsync"/> for several stations (shared entries read in parallel).</summary>
    Task<IReadOnlyDictionary<Guid, StationArrivals>> GetManyAsync(IEnumerable<Guid> stationIds, CancellationToken cancellationToken = default);
}
