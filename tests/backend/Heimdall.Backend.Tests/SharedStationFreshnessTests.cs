using Heimdall.Backend.Api.Services;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Station arrivals are shared between backend instances through the distributed cache, batched per publish.</summary>
public class SharedStationFreshnessTests
{
    private static IDistributedCache NewCache() => new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));

    [Fact]
    public async Task AnotherInstance_SeesArrivalsAndTheLearnedInterval_AfterOnePublish()
    {
        var redis = NewCache();
        var trackerA = new StationFreshnessTracker();
        var trackerB = new StationFreshnessTracker();
        var instanceA = new SharedStationFreshness(NullLogger<SharedStationFreshness>.Instance, redis, trackerA);
        var instanceB = new SharedStationFreshness(NullLogger<SharedStationFreshness>.Instance, redis, trackerB);
        var station = Guid.NewGuid();
        var start = DateTimeOffset.Parse("2026-11-13T10:00:00Z");
        for (var i = 0; i < 8; i++) trackerA.RecordArrival(station, start.AddSeconds(i * 2));

        Assert.Null(await instanceB.GetAsync(station));
        Assert.Equal(1, await instanceA.PublishAsync()); // many blocks, one write
        Assert.Equal(0, await instanceA.PublishAsync()); // nothing changed since

        var seen = await instanceB.GetAsync(station);
        Assert.Equal(start.AddSeconds(14), seen!.Value.LastArrivalAt);
        Assert.Equal(TimeSpan.FromSeconds(2), seen.Value.SampleInterval);

        // B's own newer arrival wins the time; the interval stays the better-learned one.
        trackerB.RecordArrival(station, start.AddSeconds(20));
        var merged = (await instanceB.GetManyAsync(new[] { station, Guid.NewGuid() }))[station];
        Assert.Equal(start.AddSeconds(20), merged.LastArrivalAt);
        Assert.Equal(TimeSpan.FromSeconds(2), merged.SampleInterval);
    }

    [Fact]
    public async Task WithoutADistributedCache_OnlyTheLocalMapIsUsed()
    {
        var tracker = new StationFreshnessTracker();
        var view = new SharedStationFreshness(NullLogger<SharedStationFreshness>.Instance, null, tracker);
        var station = Guid.NewGuid();
        tracker.RecordArrival(station, DateTimeOffset.UtcNow);
        Assert.Equal(0, await view.PublishAsync());
        Assert.NotNull(await view.GetAsync(station));
    }
}
