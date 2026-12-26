// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Caching.Tests;

[Collection("SequentialTelemetryAndBenchmarks")]
public sealed class ReviewerAdversarialRegressionTests
{
    [Fact]
    public async Task AddTenantPartitionedCache_OverFactoryRegisteredSingletonHybridCache_PreservesSingletonAcrossScopes()
    {
        var currentTenant = "tenant-alpha";
        var l1DisposedCount = 0;
        var services = new ServiceCollection();

        services.AddSingleton<TrackingDisposableCacheProvider>(_ =>
            new TrackingDisposableCacheProvider(() => Interlocked.Increment(ref l1DisposedCount)));

        services.AddHybridCache(
            sp => sp.GetRequiredService<TrackingDisposableCacheProvider>(),
            _ => new MemoryCacheProvider());

        // Re-Read currentTenant dynamically per scope
        // ReSharper disable once AccessToModifiedClosure
        services.AddTenantPartitionedCache(_ => currentTenant);

        await using var rootProvider = services.BuildServiceProvider();

        await using (var scope1 = rootProvider.CreateAsyncScope())
        {
            var cache1 = scope1.ServiceProvider.GetRequiredService<ICacheProvider>();
            var setRes = await cache1.SetAsync("profile", "alpha-payload");
            setRes.IsSuccess.Should().BeTrue();
        }

        // Disposing scope1 must NOT dispose the singleton inner HybridCacheProvider or its caches
        l1DisposedCount.Should().Be(0);

        await using (var scope2 = rootProvider.CreateAsyncScope())
        {
            var cache2 = scope2.ServiceProvider.GetRequiredService<ICacheProvider>();
            var getRes = await cache2.GetAsync<string>("profile");
            getRes.IsSuccess.Should().BeTrue();
            getRes.Value.Should().Be("alpha-payload");
        }

        currentTenant = "tenant-beta";
        await using (var scope3 = rootProvider.CreateAsyncScope())
        {
            var cache3 = scope3.ServiceProvider.GetRequiredService<ICacheProvider>();
            var crossTenantRes = await cache3.GetAsync<string>("profile");
            crossTenantRes.IsSuccess.Should().BeTrue();
            crossTenantRes.Value.Should().BeNull();
        }
    }

    [Fact]
    public async Task ICacheProvider_DefaultGetManyAsync_ValueTypes_DoesNotReturnPhantomDefaultHitsForMissingKeys()
    {
        ICacheProvider dimProvider = new MinimalDimCacheProvider();
        await dimProvider.SetAsync("cached_zero", 0);
        await dimProvider.SetAsync("cached_forty_two", 42);

        var intResult = await dimProvider.GetManyAsync<int>(["cached_zero", "cached_forty_two", "missing_int"]);

        intResult.IsSuccess.Should().BeTrue();
        intResult.Value.Should().HaveCount(2);
        intResult.Value.Should().ContainKey("cached_zero").WhoseValue.Should().Be(0);
        intResult.Value.Should().ContainKey("cached_forty_two").WhoseValue.Should().Be(42);
        intResult.Value.Should().NotContainKey("missing_int");

        var guidResult = await dimProvider.GetManyAsync<Guid>(["missing_guid"]);
        guidResult.IsSuccess.Should().BeTrue();
        guidResult.Value.Should().BeEmpty();
    }

    [Fact]
    public async Task HybridCacheProvider_GetAsync_ConcurrentWriteBetweenGetAndExists_ReturnsWrittenValueNotUncachedDefault()
    {
        var l1 = new RaceInjectingCacheProvider();
        using var l2 = new MemoryCacheProvider();
        var hybrid = new HybridCacheProvider(l1, l2);

        // Simulate concurrent writer populating 777 right after L1 GetAsync misses (returns 0)
        // and right before L1 ExistsAsync checks existence.
        l1.OnBeforeExists = () => l1.StoreDirect("race_int", 777);

        var getInt = await hybrid.GetAsync<int>("race_int");
        getInt.IsSuccess.Should().BeTrue();
        getInt.Value.Should().Be(777);

        var l1Str = new RaceInjectingCacheProvider();
        var hybridStr = new HybridCacheProvider(l1Str, l2);
        l1Str.OnBeforeExists = () => l1Str.StoreDirect("race_str", "Alice");

        var factoryCalled = false;
        var gocStr = await hybridStr.GetOrCreateAsync("race_str", _ =>
        {
            factoryCalled = true;
            return Task.FromResult("Bob");
        });

        gocStr.IsSuccess.Should().BeTrue();
        gocStr.Value.Should().Be("Alice");
        factoryCalled.Should().BeFalse();
    }

    [Fact]
    public async Task SetWithTagsAsync_InMemoryAndTenantProviders_PreservesTagsFromCacheEntryOptionsWithoutMutatingOptions()
    {
        using var memory = new MemoryCacheProvider();
        var callerOptions = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
            Tags = ["from-options"]
        };

        await memory.SetWithTagsAsync("product:10", "Laptop", ["from-param"], callerOptions);

        // Caller options instance must not be mutated
        callerOptions.Tags.Should().Equal(["from-options"]);

        // Evicting by the tag supplied in options.Tags must evict the item
        await memory.RemoveByTagAsync("from-options");
        (await memory.ExistsAsync("product:10")).Value.Should().BeFalse();

        // Same contract on TenantPartitionedCacheProvider
        var tenantCache = new TenantPartitionedCacheProvider(memory, () => "tenant-1");
        await tenantCache.SetWithTagsAsync("product:20", "Phone", ["from-param"], callerOptions);
        callerOptions.Tags.Should().Equal(["from-options"]);

        await tenantCache.RemoveByTagAsync("from-options");
        (await tenantCache.ExistsAsync("product:20")).Value.Should().BeFalse();
    }

    private sealed class TrackingDisposableCacheProvider(Action onDispose) : ICacheProvider, IDisposable
    {
        private readonly MemoryCacheProvider _inner = new();

        public void Dispose()
        {
            onDispose();
            _inner.Dispose();
        }

        public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            _inner.GetAsync<T>(key, cancellationToken);

        public Task<Result<T>> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, CacheEntryOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.GetOrCreateAsync(key, factory, options, cancellationToken);

        public Task<Result<bool>> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.SetAsync(key, value, options, cancellationToken);

        public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            _inner.RemoveAsync(key, cancellationToken);

        public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            _inner.ExistsAsync(key, cancellationToken);

        public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            _inner.RemoveByPrefixAsync(prefix, cancellationToken);
    }

    private sealed class MinimalDimCacheProvider : ICacheProvider
    {
        private readonly ConcurrentDictionary<string, object?> _store = new(StringComparer.Ordinal);

        public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_store.TryGetValue(key, out var val))
            {
                return Task.FromResult(Result<T?>.Success((T?)val));
            }

            return Task.FromResult(Result<T?>.Success(default));
        }

        public async Task<Result<T>> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                return Result<T>.Success((T)existing!);
            }

            var created = await factory(cancellationToken);
            _store[key] = created;
            return Result<T>.Success(created);
        }

        public Task<Result<bool>> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _store[key] = value;
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(_store.TryRemove(key, out _)));

        public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Result<bool>.Success(_store.ContainsKey(key)));
        }

        public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            foreach (var k in _store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _store.TryRemove(k, out _);
            }

            return Task.FromResult(Result<bool>.Success(true));
        }
    }

    private sealed class RaceInjectingCacheProvider : ICacheProvider
    {
        private readonly ConcurrentDictionary<string, object?> _store = new(StringComparer.Ordinal);

        public Action? OnBeforeExists { get; set; }

        public void StoreDirect<T>(string key, T value) => _store[key] = value;

        public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var val))
            {
                return Task.FromResult(Result<T?>.Success((T?)val));
            }

            return Task.FromResult(Result<T?>.Success(default));
        }

        public async Task<Result<T>> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        {
            var created = await factory(cancellationToken);
            _store[key] = created;
            return Result<T>.Success(created);
        }

        public Task<Result<bool>> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        {
            _store[key] = value;
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(_store.TryRemove(key, out _)));

        public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
        {
            var hook = OnBeforeExists;
            OnBeforeExists = null;
            hook?.Invoke();
            return Task.FromResult(Result<bool>.Success(_store.ContainsKey(key)));
        }

        public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));
    }

    [Fact]
    public void CacheDiagnostics_AllSpanNames_Tags_AndMetricCounters_MatchExactSpecification()
    {
        var capturedActivities = new ConcurrentBag<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = act =>
            {
                if (Equals(act.GetTagItem("cache.provider"), "diag_unit_probe"))
                {
                    capturedActivities.Add(act);
                }
            }
        };
        ActivitySource.AddActivityListener(activityListener);

        var expectedSpans = new (string Op, string ExpectedName)[]
        {
            ("get", "Cache get"),
            ("set", "Cache set"),
            ("get_or_create", "Cache get_or_create"),
            ("remove", "Cache remove"),
            ("remove_by_prefix", "Cache remove_by_prefix"),
            ("remove_by_tag", "Cache remove_by_tag"),
            ("remove_by_tags", "Cache remove_by_tags"),
            ("exists", "Cache exists"),
            ("set_with_tags", "Cache set_with_tags"),
            ("custom_op", "Cache custom_op")
        };

        foreach (var (op, expectedName) in expectedSpans)
        {
            using var act = CacheDiagnostics.StartActivity(op, "diag_unit_probe", $"k:{op}");
            act.Should().NotBeNull();
            act!.DisplayName.Should().Be(expectedName);
            act.GetTagItem("cache.operation").Should().Be(op);
            act.GetTagItem("cache.provider").Should().Be("diag_unit_probe");
            act.GetTagItem("cache.key").Should().Be("[redacted]");

            using var rawAct = CacheDiagnostics.StartActivity(op, "diag_unit_probe", $"k:{op}", includeSensitiveKey: true);
            rawAct!.GetTagItem("cache.key").Should().Be($"k:{op}");
        }

        var measurements = new ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == CacheDiagnostics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in tags)
            {
                dict[kv.Key] = kv.Value;
            }

            if (dict.TryGetValue("cache.provider", out var p) && Equals(p, "meter_unit_probe"))
            {
                measurements.Add((instrument.Name, measurement, dict));
            }
        });
        meterListener.Start();

        CacheDiagnostics.RecordHit("meter_unit_probe", "get_op");
        CacheDiagnostics.RecordMiss("meter_unit_probe", "miss_op");
        CacheDiagnostics.RecordStampedePrevented("meter_unit_probe");
        CacheDiagnostics.RecordEviction("meter_unit_probe", "capacity_lru", 3);
        CacheDiagnostics.RecordEviction("meter_unit_probe", "ignored_zero", 0);
        CacheDiagnostics.RecordEviction("meter_unit_probe", "ignored_neg", -2);
        CacheDiagnostics.RecordError("meter_unit_probe", "ERR_CODE_42");

        measurements.Should().HaveCount(5);
        measurements.Should().Contain(m => m.Instrument == "cache.hits" && m.Value == 1 && Equals(m.Tags["cache.operation"], "get_op"));
        measurements.Should().Contain(m => m.Instrument == "cache.misses" && m.Value == 1 && Equals(m.Tags["cache.operation"], "miss_op"));
        measurements.Should().Contain(m => m.Instrument == "cache.stampedes_prevented" && m.Value == 1);
        measurements.Should().Contain(m => m.Instrument == "cache.evictions" && m.Value == 3 && Equals(m.Tags["eviction.reason"], "capacity_lru"));
        measurements.Should().Contain(m => m.Instrument == "cache.errors" && m.Value == 1 && Equals(m.Tags["error.code"], "ERR_CODE_42"));
    }

    [Fact]
    public async Task CacheInvalidator_LogsOnlyOnConfirmedInvalidations_AndHandlesNullLogger()
    {
        var provider = Substitute.For<ITaggedCacheProvider>();
        var logger = new RecordingLogger<CacheInvalidator>();
        var invalidator = new CacheInvalidator(provider, logger);

        // 1. InvalidateAsync: logs ONLY when IsSuccess && Value == true
        provider.RemoveAsync("k_true", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        provider.RemoveAsync("k_false", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        provider.RemoveAsync("k_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Failure(new Error("E", "fail")));

        (await invalidator.InvalidateAsync("k_true")).Value.Should().BeTrue();
        logger.Events.Should().ContainSingle(e => e.EventId.Id == 3 && e.Message.Contains("k_true"));

        logger.Events.Clear();
        (await invalidator.InvalidateAsync("k_false")).Value.Should().BeFalse();
        (await invalidator.InvalidateAsync("k_fail")).IsFailure.Should().BeTrue();
        logger.Events.Should().BeEmpty();

        // 2. InvalidateManyAsync: logs on IsSuccess, does not log on Failure
        provider.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Success(4));
        (await invalidator.InvalidateManyAsync(["a", "b"])).Value.Should().Be(4);
        logger.Events.Should().ContainSingle(e => e.EventId.Id == 4 && e.Message.Contains('4'));

        logger.Events.Clear();
        provider.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Failure(new Error("E", "fail")));
        (await invalidator.InvalidateManyAsync(["a"])).IsFailure.Should().BeTrue();
        logger.Events.Should().BeEmpty();

        // 3. Null logger works without throwing
        var noLogInvalidator = new CacheInvalidator(provider, logger: null);
        provider.RemoveAsync("k_true", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        provider.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Success(1));
        (await noLogInvalidator.InvalidateAsync("k_true")).Value.Should().BeTrue();
        (await noLogInvalidator.InvalidateManyAsync(["k_true"])).Value.Should().Be(1);
    }

    [Fact]
    public async Task OptionsBoundaries_StaleWindowMinComparison_AndDefaultInterfaceContracts()
    {
        // MemoryCacheOptions exact boundaries & non-empty exception messages
        var memOpts = new MemoryCacheOptions
        {
            CompactPercentage = 0.05
        };
        memOpts.CompactPercentage.Should().Be(0.05);
        memOpts.CompactPercentage = 0.50;
        memOpts.CompactPercentage.Should().Be(0.50);

        Assert.Throws<ArgumentOutOfRangeException>(() => memOpts.CompactPercentage = 0.0499).Message.Should().NotBeNullOrWhiteSpace();
        Assert.Throws<ArgumentOutOfRangeException>(() => memOpts.CompactPercentage = 0.5001).Message.Should().NotBeNullOrWhiteSpace();
        Assert.Throws<ArgumentOutOfRangeException>(() => memOpts.MaxCapacity = 0).Message.Should().NotBeNullOrWhiteSpace();
        Assert.Throws<ArgumentOutOfRangeException>(() => memOpts.ExpirationScanFrequency = TimeSpan.Zero).Message.Should().NotBeNullOrWhiteSpace();

        // CacheEntryOptions non-empty exception messages
        var entryOpts = new CacheEntryOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => entryOpts.AbsoluteExpirationRelativeToNow = TimeSpan.Zero).Message.Should().NotBeNullOrWhiteSpace();
        Assert.Throws<ArgumentOutOfRangeException>(() => entryOpts.SlidingExpiration = TimeSpan.FromDays(3651)).Message.Should().NotBeNullOrWhiteSpace();

        // Combined Absolute + Sliding + FailSafeMaxStale where AbsoluteExpiration < LastAccessedAt + SlidingExpiration
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        using var mem = new MemoryCacheProvider(Options.Create(new MemoryCacheOptions()), clock);
        await mem.SetAsync("stale_combo", "stale_ok", new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1),
            SlidingExpiration = TimeSpan.FromMinutes(5),
            FailSafeMaxStale = TimeSpan.FromMinutes(1)
        });

        // At t = 2m30s: Absolute (1m) + FailSafeMaxStale (1m) = 2m has PASSED, even though Sliding (5m) + 1m = 6m has not!
        clock.Advance(TimeSpan.FromSeconds(150));
        var staleFail = await mem.GetOrCreateAsync<string>("stale_combo", _ => throw new InvalidOperationException("DB down"));
        staleFail.IsFailure.Should().BeTrue("stale window must anchor to min(AbsoluteExpiration, LastAccessedAt + SlidingExpiration)");

        // Stored null read as non-nullable value type must be treated as a type-mismatch miss (never fabricating default(T) hits)
        await mem.SetAsync<string?>("null_box", null, CacheEntryOptions.FromAbsoluteWithFailSafe(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)));
        (await mem.GetManyAsync<int>(["null_box"])).Value.Should().BeEmpty("a cached null reference is not a valid non-nullable int");
        (await mem.GetManyAsync<int?>(["null_box"])).Value.Should().ContainKey("null_box").WhoseValue.Should().BeNull();
        clock.Advance(TimeSpan.FromMinutes(2)); // expire active TTL into fail-safe stale window
        (await mem.GetOrCreateAsync<int>("null_box", _ => throw new InvalidOperationException("DB down"))).IsFailure.Should().BeTrue(
            "fail-safe stale fallback must not fabricate 0 from a cached null reference when T is a non-nullable int");
        await mem.SetAsync<string?>("null_box_sliding", null, CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(2)));
        clock.Advance(TimeSpan.FromSeconds(90));
        (await mem.GetAsync<int>("null_box_sliding")).Value.Should().Be(0); // type-mismatch miss must NOT refresh LastAccessedAt
        clock.Advance(TimeSpan.FromSeconds(45));
        (await mem.ExistsAsync("null_box_sliding")).Value.Should().BeFalse("type-mismatch miss on GetAsync<int> must not refresh sliding expiration of stored null");
        await mem.SetAsync<string?>("null_box_live", null);
        var recomputedInt = await mem.GetOrCreateAsync<int>("null_box_live", _ => Task.FromResult(9));
        recomputedInt.IsSuccess.Should().BeTrue();
        recomputedInt.Value.Should().Be(9, "GetOrCreateAsync<int> on a cached null reference must treat it as a type-mismatch miss and invoke factory");

        // DI extension argument guards & configure callback
        IServiceCollection? nullServices = null;
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddHybridCache(_ => mem, _ => mem));
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddTenantPartitionedCache(_ => "t"));
        var configuredServices = new ServiceCollection();
        configuredServices.AddMemoryCacheProvider(o => o.MaxCapacity = 321);
        using var sp = configuredServices.BuildServiceProvider();
        sp.GetRequiredService<IOptions<MemoryCacheOptions>>().Value.MaxCapacity.Should().Be(321);

        // ICacheProvider DIMs: empty key handling & RemoveManyAsync exact hit count
        ICacheProvider dim = new MinimalDimCacheProvider();
        await dim.SetAsync("k1", "v1");
        (await dim.GetManyAsync<string>(["", "k1"])).Value.Should().ContainSingle().Which.Key.Should().Be("k1");
        (await dim.RemoveManyAsync(["", "k1", "absent_k"])).Value.Should().Be(1);
    }

    [Fact]
    public async Task TenantAndHybridProviders_GuardClauses_PreCancelledTokens_AndL2ExistsFaultDegradation()
    {
        using var l1 = new MemoryCacheProvider();
        var faultyL2 = Substitute.For<ICacheProvider>();
        faultyL2.GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        faultyL2.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 socket fault"));
        faultyL2.GetOrCreateAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<Func<CancellationToken, Task<string>>>(1)(ci.ArgAt<CancellationToken>(3)).ContinueWith(t => Result<string>.Success(t.Result)));
        faultyL2.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Success(3));

        var hybrid = new HybridCacheProvider(l1, faultyL2);
        await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.GetOrCreateAsync<string>(null!, _ => Task.FromResult("x")));

        // L2 ExistsAsync throwing degrades cleanly to cache miss on GetAsync and proceeds to factory on GetOrCreateAsync
        (await hybrid.GetAsync<string>("fault_k")).Value.Should().BeNull();
        (await hybrid.GetOrCreateAsync("fault_k", _ => Task.FromResult("computed_ok"))).Value.Should().Be("computed_ok");

        // Cached null in HybridCacheProvider GetOrCreateAsync returns null without invoking factory
        await l1.SetAsync<string?>("explicit_null", null);
        var nullFactoryCalled = false;
        var nullGoc = await hybrid.GetOrCreateAsync<string?>("explicit_null", _ =>
        {
            nullFactoryCalled = true;
            return Task.FromResult<string?>("should_not_run");
        });
        nullGoc.IsSuccess.Should().BeTrue();
        nullGoc.Value.Should().BeNull();
        nullFactoryCalled.Should().BeFalse();

        // RemoveManyAsync returns Math.Max(l1Count, l2Count)
        await l1.SetAsync("rm1", "v1");
        (await hybrid.RemoveManyAsync(["rm1", "rm2", "rm3"])).Value.Should().Be(3);

        // TenantPartitionedCacheProvider argument guards, PartitionOptions(null), and non-hybrid CacheEntryOptions preservation
        var innerMock = Substitute.For<ICacheProvider>();
        CacheEntryOptions? capturedOpts = null;
        innerMock.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<CacheEntryOptions?>(o => capturedOpts = o), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(true));

        var tenant = new TenantPartitionedCacheProvider(innerMock, () => "t1");
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenant.GetOrCreateAsync<string>("k", null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenant.SetWithTagsAsync("k", "v", null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenant.RemoveManyAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenant.GetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenant.SetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenant.RemoveByTagsAsync(null!));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tenant.GetManyAsync<string>(["k"], cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hybrid.GetOrCreateAsync("k", _ => Task.FromResult("v"), cancellationToken: cts.Token));

        await tenant.SetAsync("null_opts_k", "val", null);
        capturedOpts.Should().BeNull();

        await tenant.SetAsync("plain_opts_k", "val", new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(4),
            SlidingExpiration = TimeSpan.FromMinutes(2),
            FailSafeMaxStale = TimeSpan.FromSeconds(45),
            Tags = ["raw_tag"]
        });
        capturedOpts.Should().NotBeNull();
        capturedOpts!.AbsoluteExpirationRelativeToNow.Should().Be(TimeSpan.FromMinutes(4));
        capturedOpts.SlidingExpiration.Should().Be(TimeSpan.FromMinutes(2));
        capturedOpts.FailSafeMaxStale.Should().Be(TimeSpan.FromSeconds(45));
        capturedOpts.Tags.Should().Equal(["tenant:t1:tag:raw_tag"]);
    }

    [Fact]
    public async Task MemoryHybridAndTenant_OrdinalCaseSensitivity_KeysTagsAndPrefixesAreStrictlyCaseSensitive()
    {
        using var mem = new MemoryCacheProvider();
        await mem.SetWithTagsAsync("User:42", "UpperUser", ["Tag:Alpha"]);
        await mem.SetWithTagsAsync("user:42", "LowerUser", ["tag:alpha"]);

        (await mem.GetAsync<string>("User:42")).Value.Should().Be("UpperUser");
        (await mem.GetAsync<string>("user:42")).Value.Should().Be("LowerUser");

        var many = await mem.GetManyAsync<string>(["User:42", "user:42"]);
        many.Value["User:42"].Should().Be("UpperUser");
        many.Value["user:42"].Should().Be("LowerUser");

        // Case-sensitive tag removal must evict only "Tag:Alpha", preserving "tag:alpha"
        await mem.RemoveByTagAsync("Tag:Alpha");
        (await mem.ExistsAsync("User:42")).Value.Should().BeFalse();
        (await mem.GetAsync<string>("user:42")).Value.Should().Be("LowerUser");

        // Case-sensitive prefix removal must evict only "User:", preserving "user:42"
        await mem.SetAsync("User:99", "Upper99");
        await mem.RemoveByPrefixAsync("User:");
        (await mem.ExistsAsync("User:99")).Value.Should().BeFalse();
        (await mem.GetAsync<string>("user:42")).Value.Should().Be("LowerUser");

        // Tenant IDs differing only in ASCII case must remain strictly isolated
        string currentTenant = "AcmeCorp";
        var partitioned = new TenantPartitionedCacheProvider(mem, () => currentTenant);
        await partitioned.SetAsync("secret", "upper-tenant-secret");
        currentTenant = "acmecorp";
        (await partitioned.GetAsync<string>("secret")).Value.Should().BeNull();
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Events { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Events.Add((logLevel, eventId, formatter(state, exception)));
        }
    }
}
