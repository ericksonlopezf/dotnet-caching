// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Result;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Caching.Tests;

[Collection("SequentialTelemetryAndBenchmarks")]
public sealed class ProviderTelemetryAndBoundaryMutationTests
{
    private sealed record MetricSample(
        string Instrument,
        long Value,
        string? Provider,
        string? Operation,
        string? ErrorCode,
        string? EvictionReason);

    private sealed class TelemetryCapture : IDisposable
    {
        private readonly ActivityListener _activityListener;
        private readonly MeterListener _meterListener;
        private readonly bool _previousSensitive;

        public ConcurrentQueue<Activity> StoppedActivities { get; } = new();
        public ConcurrentQueue<MetricSample> Metrics { get; } = new();

        public TelemetryCapture()
        {
            _previousSensitive = CacheDiagnostics.IncludeSensitiveKeyTags;
            CacheDiagnostics.IncludeSensitiveKeyTags = true;

            _activityListener = new ActivityListener
            {
                ShouldListenTo = static s => s.Name == CacheDiagnostics.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => StoppedActivities.Enqueue(a)
            };
            ActivitySource.AddActivityListener(_activityListener);

            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == CacheDiagnostics.MeterName)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            _meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            {
                string? provider = null;
                string? operation = null;
                string? errorCode = null;
                string? evictionReason = null;

                foreach (var tag in tags)
                {
                    switch (tag.Key)
                    {
                        case "cache.provider":
                            provider = tag.Value as string;
                            break;
                        case "cache.operation":
                            operation = tag.Value as string;
                            break;
                        case "error.code":
                            errorCode = tag.Value as string;
                            break;
                        case "eviction.reason":
                            evictionReason = tag.Value as string;
                            break;
                    }
                }

                Metrics.Enqueue(new MetricSample(
                    instrument.Name,
                    measurement,
                    provider,
                    operation,
                    errorCode,
                    evictionReason));
            });
            _meterListener.Start();
        }

        public void Clear()
        {
            while (StoppedActivities.TryDequeue(out _))
            {
            }

            while (Metrics.TryDequeue(out _))
            {
            }
        }

        public void Dispose()
        {
            _meterListener.Dispose();
            _activityListener.Dispose();
            CacheDiagnostics.IncludeSensitiveKeyTags = _previousSensitive;
        }
    }

    private sealed class FaultingHybridCache : HybridCache
    {
        public override ValueTask<T> GetOrCreateAsync<TState, T>(
            string key,
            TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated HybridCache GetOrCreate fault");

        public override ValueTask SetAsync<T>(
            string key,
            T value,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated HybridCache Set fault");

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated HybridCache Remove fault");

        public override ValueTask RemoveAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated HybridCache RemoveMany fault");

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated HybridCache RemoveByTag fault");

        public override ValueTask RemoveByTagAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated HybridCache RemoveByTags fault");
    }

    [Fact]
    public void StartActivity_WhenListenerDeclinesSampling_ReturnsNullWithoutSettingTags()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = static s => s.Name == CacheDiagnostics.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None
        };
        ActivitySource.AddActivityListener(listener);

        var activity = CacheDiagnostics.StartActivity("get", "memory", "unsampled:key");
        activity.Should().BeNull();
    }

    [Fact]
    public async Task HybridCacheProvider_OperationsAndDegradation_EmitExactSpansAndMetrics()
    {
        using var capture = new TelemetryCapture();
        var l1 = new MemoryCacheProvider();
        var l2 = new MemoryCacheProvider();
        var hybrid = new HybridCacheProvider(l1, l2);

        // 1. GetAsync Miss -> L2 Hit -> L1 Hit
        (await hybrid.GetAsync<string>("hyb:k1")).Value.Should().BeNull();
        capture.StoppedActivities.Should().Contain(a =>
            a.IsStopped &&
            (string?)a.GetTagItem("cache.provider") == "hybrid" &&
            (string?)a.GetTagItem("cache.operation") == "get" &&
            (string?)a.GetTagItem("cache.key") == "hyb:k1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "hybrid" && m.Operation == "get");

        await l2.SetAsync("hyb:k1", "v1");
        capture.Clear();
        (await hybrid.GetAsync<string>("hyb:k1")).Value.Should().Be("v1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "hybrid" && m.Operation == "L2");

        capture.Clear();
        (await hybrid.GetAsync<string>("hyb:k1")).Value.Should().Be("v1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "hybrid" && m.Operation == "L1");

        // 2. GetOrCreateAsync L1 Hit & L2 Hit
        capture.Clear();
        (await hybrid.GetOrCreateAsync("hyb:k1", _ => Task.FromResult("new"))).Value.Should().Be("v1");
        capture.StoppedActivities.Should().Contain(a =>
            a.IsStopped &&
            (string?)a.GetTagItem("cache.provider") == "hybrid" &&
            (string?)a.GetTagItem("cache.operation") == "get_or_create");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "hybrid" && m.Operation == "L1");

        await l2.SetAsync("hyb:k2", "v2");
        capture.Clear();
        (await hybrid.GetOrCreateAsync("hyb:k2", _ => Task.FromResult("new"))).Value.Should().Be("v2");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "hybrid" && m.Operation == "L2");

        // 3. All operational spans on healthy HybridCacheProvider
        capture.Clear();
        await hybrid.SetAsync("hyb:s1", "val");
        await hybrid.SetWithTagsAsync("hyb:st1", "val", ["t1"]);
        await hybrid.ExistsAsync("hyb:s1");
        await hybrid.GetManyAsync<string>(["hyb:s1", "hyb:missing"]);
        await hybrid.SetManyAsync([new KeyValuePair<string, string>("hyb:sm1", "v")]);
        await hybrid.ExpireAsync("hyb:s1", TimeSpan.FromMinutes(2));
        await hybrid.RefreshAsync("hyb:s1");
        await hybrid.RemoveAsync("hyb:s1");
        await hybrid.RemoveByPrefixAsync("hyb:sm");
        await hybrid.RemoveManyAsync(Array.Empty<string>());
        await hybrid.RemoveManyAsync(["hyb:st1"]);
        await hybrid.RemoveByTagAsync("t1");
        await hybrid.RemoveByTagsAsync(["t1", "t2"]);

        string[] expectedOps =
        [
            "set", "set_with_tags", "exists", "get_many", "set_many",
            "expire", "refresh", "remove", "remove_by_prefix", "remove_many",
            "remove_by_tag", "remove_by_tags"
        ];
        foreach (var op in expectedOps)
        {
            capture.StoppedActivities.Should().Contain(
                a => a.IsStopped && (string?)a.GetTagItem("cache.provider") == "hybrid" && (string?)a.GetTagItem("cache.operation") == op,
                $"expected hybrid span for operation '{op}'");
        }

        // 4. Faulting tagged L2 & non-tagged L2 error metrics
        var faultTaggedL2 = Substitute.For<ITaggedCacheProvider>();
        faultTaggedL2.GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<string?>>>(_ => throw new InvalidOperationException("l2 get fault"));
        faultTaggedL2.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 set fault"));
        faultTaggedL2.SetWithTagsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 tag set fault"));
        faultTaggedL2.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 rem fault"));
        faultTaggedL2.RemoveByPrefixAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 pref fault"));
        faultTaggedL2.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 exists fault"));
        faultTaggedL2.GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<IReadOnlyDictionary<string, string>>>>(_ => throw new InvalidOperationException("l2 getmany fault"));
        faultTaggedL2.SetManyAsync(Arg.Any<IEnumerable<KeyValuePair<string, string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 setmany fault"));
        faultTaggedL2.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<long>>>(_ => throw new InvalidOperationException("l2 remmany fault"));
        faultTaggedL2.ExpireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 expire fault"));
        faultTaggedL2.RefreshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 refresh fault"));
        faultTaggedL2.RemoveByTagAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 tagrem fault"));

        var degradedHybrid = new HybridCacheProvider(new MemoryCacheProvider(), faultTaggedL2);
        capture.Clear();

        await degradedHybrid.GetAsync<string>("deg:k1");
        await degradedHybrid.SetAsync("deg:k2", "v");
        await degradedHybrid.SetWithTagsAsync("deg:k3", "v", ["tagA"]);
        await degradedHybrid.RemoveAsync("deg:k2");
        await degradedHybrid.RemoveByPrefixAsync("deg:");
        await degradedHybrid.ExistsAsync("deg:missing");
        await degradedHybrid.GetManyAsync<string>(["deg:missing"]);
        await degradedHybrid.SetManyAsync([new KeyValuePair<string, string>("deg:k4", "v")]);
        await degradedHybrid.RemoveManyAsync(["deg:missing"]);
        await degradedHybrid.ExpireAsync("deg:k4", TimeSpan.FromMinutes(1));
        await degradedHybrid.RefreshAsync("deg:k4");
        await degradedHybrid.RemoveByTagAsync("tagA");

        string[] expectedErrorCodes =
        [
            "L2_GET_FAILED", "L2_SET_FAILED", "L2_TAG_SET_FAILED", "L2_REMOVE_FAILED",
            "L2_PREFIX_REMOVE_FAILED", "L2_EXISTS_FAILED", "L2_GET_MANY_FAILED",
            "L2_SET_MANY_FAILED", "L2_REMOVE_MANY_FAILED", "L2_EXPIRE_FAILED",
            "L2_REFRESH_FAILED", "L2_TAG_REMOVE_FAILED"
        ];
        foreach (var code in expectedErrorCodes)
        {
            capture.Metrics.Should().Contain(
                m => m.Instrument == "cache.errors" && m.Provider == "hybrid" && m.ErrorCode == code,
                $"expected hybrid error code '{code}'");
        }

        // Non-tagged L2 SetWithTagsAsync fallback L2_SET_FAILED & GetOrCreateAsync L2_GET_OR_CREATE_FAILED vs factory exception
        var nonTaggedL2 = Substitute.For<ICacheProvider>();
        nonTaggedL2.GetAsync<int>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<int>.Success(0)));
        nonTaggedL2.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<bool>.Success(false)));
        nonTaggedL2.SetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("untagged set fault"));
        nonTaggedL2.GetOrCreateAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<int>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<int>>>(_ => throw new InvalidOperationException("l2 getorcreate fault"));

        var nonTaggedHybrid = new HybridCacheProvider(new MemoryCacheProvider(), nonTaggedL2);
        capture.Clear();
        await nonTaggedHybrid.SetWithTagsAsync("nt:1", 10, ["t1"]);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "hybrid" && m.ErrorCode == "L2_SET_FAILED");

        capture.Clear();
        (await nonTaggedHybrid.GetOrCreateAsync("nt:2", _ => Task.FromResult(42))).Value.Should().Be(42);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "hybrid" && m.ErrorCode == "L2_GET_OR_CREATE_FAILED");

        // Factory exception inside L2 GetOrCreateAsync must NOT record L2_GET_OR_CREATE_FAILED
        var passThroughL2 = Substitute.For<ICacheProvider>();
        passThroughL2.GetAsync<int>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<int>.Success(0)));
        passThroughL2.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<bool>.Success(false)));
        passThroughL2.GetOrCreateAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<int>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var f = ci.ArgAt<Func<CancellationToken, Task<int>>>(1);
                return Result<int>.Success(await f(CancellationToken.None));
            });

        var factoryErrHybrid = new HybridCacheProvider(new MemoryCacheProvider(), passThroughL2);
        capture.Clear();
        var factoryRes = await factoryErrHybrid.GetOrCreateAsync<int>("nt:3", _ => throw new InvalidOperationException("user factory fault"));
        factoryRes.IsFailure.Should().BeTrue();
        capture.Metrics.Should().NotContain(m => m.ErrorCode == "L2_GET_OR_CREATE_FAILED");

        // TryReadL2Async Result.Failure codes & default value reread failure
        var resultFailL2 = Substitute.For<ICacheProvider>();
        resultFailL2.GetAsync<int>("rf:get", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<int>.Failure(new Error("Custom.L2Get", "fail"))));
        resultFailL2.GetAsync<int>("rf:exists", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<int>.Success(0)));
        resultFailL2.ExistsAsync("rf:exists", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<bool>.Failure(new Error("Custom.L2Exists", "fail"))));

        var rereadCalls = 0;
        resultFailL2.GetAsync<int>("rf:reread", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Interlocked.Increment(ref rereadCalls) == 1
                ? Result<int>.Success(0)
                : Result<int>.Failure(new Error("Custom.Reread", "fail"))));
        resultFailL2.ExistsAsync("rf:reread", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<bool>.Success(true)));

        var rfHybrid = new HybridCacheProvider(new MemoryCacheProvider(), resultFailL2);
        capture.Clear();
        await rfHybrid.GetAsync<int>("rf:get");
        await rfHybrid.GetAsync<int>("rf:exists");
        (await rfHybrid.GetAsync<int>("rf:reread")).Value.Should().Be(0);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.ErrorCode == "Custom.L2Get");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.ErrorCode == "Custom.L2Exists");
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_OperationsAndFaults_EmitExactSpansAndMetrics()
    {
        using var capture = new TelemetryCapture();
        var services = new ServiceCollection();
        services.AddMicrosoftHybridCache();
        await using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<MicrosoftHybridCacheProvider>();

        // Healthy operations: Get Miss, Set, Get Hit, GetOrCreate, SetWithTags, Exists, Remove, RemoveMany, RemoveByPrefix, RemoveByTag, RemoveByTags
        (await provider.GetAsync<string>("msh:k1")).Value.Should().BeNull();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "microsoft-hybrid" && m.Operation == "GetAsync");

        await provider.SetAsync("msh:k1", "val1");
        capture.Clear();
        (await provider.GetAsync<string>("msh:k1")).Value.Should().Be("val1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "microsoft-hybrid" && m.Operation == "GetAsync");

        capture.Clear();
        await provider.GetOrCreateAsync("msh:k2", _ => Task.FromResult("val2"));
        await provider.SetWithTagsAsync("msh:k3", "val3", ["mtag1"]);
        await provider.SetAsync("msh:p1", "pval");
        await provider.ExistsAsync("msh:k1");
        await provider.RemoveAsync("msh:k1");
        await provider.RemoveManyAsync(["msh:k2"]);
        await provider.RemoveByPrefixAsync("msh:p");
        await provider.RemoveByTagAsync("mtag1");
        await provider.RemoveByTagsAsync(["mtag1", "mtag2"]);

        string[] expectedOps =
        [
            "get_or_create", "set_with_tags", "set", "exists",
            "remove", "remove_many", "remove_by_prefix", "remove_by_tag", "remove_by_tags"
        ];
        foreach (var op in expectedOps)
        {
            capture.StoppedActivities.Should().Contain(
                a => a.IsStopped && (string?)a.GetTagItem("cache.provider") == "microsoft-hybrid" && (string?)a.GetTagItem("cache.operation") == op,
                $"expected microsoft-hybrid span for operation '{op}'");
        }

        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "microsoft-hybrid" && m.EvictionReason == "explicit");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "microsoft-hybrid" && m.EvictionReason == "explicit_bulk");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "microsoft-hybrid" && m.EvictionReason == "prefix");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "microsoft-hybrid" && m.EvictionReason == "tag");

        // Faulting HybridCache error metrics & failure Result error codes
        var faultingProvider = new MicrosoftHybridCacheProvider(new FaultingHybridCache());
        capture.Clear();

        (await faultingProvider.GetAsync<string>("f:1")).Error.Code.Should().Be("Cache.Hybrid.GetFailed");
        (await faultingProvider.GetOrCreateAsync("f:2", _ => Task.FromResult("v"))).Error.Code.Should().Be("Cache.Hybrid.FactoryFailed");
        (await faultingProvider.SetAsync("f:3", "v")).Error.Code.Should().Be("Cache.Hybrid.SetFailed");
        (await faultingProvider.SetWithTagsAsync("f:4", "v", ["t"])).Error.Code.Should().Be("Cache.Hybrid.TagSetFailed");
        (await faultingProvider.RemoveAsync("f:5")).Error.Code.Should().Be("Cache.Hybrid.RemoveFailed");
        (await faultingProvider.RemoveManyAsync(["f:6"])).Error.Code.Should().Be("Cache.Hybrid.RemoveManyFailed");
        (await faultingProvider.RemoveByPrefixAsync("tenant:t1:")).Error.Code.Should().Be("Cache.Hybrid.PrefixRemoveFailed");
        (await faultingProvider.RemoveByTagAsync("t")).Error.Code.Should().Be("Cache.Hybrid.TagRemoveFailed");
        (await faultingProvider.RemoveByTagsAsync(["t1", "t2"])).Error.Code.Should().Be("Cache.Hybrid.TagsRemoveFailed");

        var throwingDist = Substitute.For<Microsoft.Extensions.Caching.Distributed.IDistributedCache>();
        throwingDist.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<byte[]?>>(_ => throw new InvalidOperationException("dist exists fault"));
        var faultingExistsProvider = new MicrosoftHybridCacheProvider(new FaultingHybridCache(), localCache: null, distributedCache: throwingDist);
        (await faultingExistsProvider.ExistsAsync("f:7")).Error.Code.Should().Be("Cache.Hybrid.ExistsFailed");

        string[] expectedFaultCodes =
        [
            "HYBRID_GET_FAILED", "FACTORY_FAILED", "HYBRID_SET_FAILED", "HYBRID_TAG_SET_FAILED",
            "HYBRID_REMOVE_FAILED", "HYBRID_REMOVE_MANY_FAILED", "HYBRID_PREFIX_REMOVE_FAILED",
            "HYBRID_TAG_REMOVE_FAILED", "HYBRID_TAGS_REMOVE_FAILED", "HYBRID_EXISTS_FAILED"
        ];
        foreach (var code in expectedFaultCodes)
        {
            capture.Metrics.Should().Contain(
                m => m.Instrument == "cache.errors" && m.Provider == "microsoft-hybrid" && m.ErrorCode == code,
                $"expected microsoft-hybrid error code '{code}'");
        }
    }

    [Fact]
    public async Task MemoryCacheProvider_AllOperationsEvictionsAndFailSafe_EmitExactSpansAndMetrics()
    {
        using var capture = new TelemetryCapture();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        using var memory = new MemoryCacheProvider(
            new MemoryCacheOptions { MaxCapacity = 2, CompactPercentage = 0.5 },
            clock);

        // Miss -> Set -> Hit -> GetOrCreate Hit -> Expired Eviction on GetAsync & GetManyAsync
        (await memory.GetAsync<string>("mem:1")).Value.Should().BeNull();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "memory" && m.Operation == "GetAsync");

        await memory.SetAsync("mem:1", "v1", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(10)));
        capture.Clear();
        (await memory.GetAsync<string>("mem:1")).Value.Should().Be("v1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "memory" && m.Operation == "GetAsync");

        capture.Clear();
        (await memory.GetOrCreateAsync("mem:1", _ => Task.FromResult("v2"))).Value.Should().Be("v1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "memory" && m.Operation == "GetOrCreateAsync");

        // Type mismatch miss in GetAsync and GetManyAsync
        capture.Clear();
        (await memory.GetAsync<int>("mem:1")).Value.Should().Be(0);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "memory" && m.Operation == "GetAsync");

        capture.Clear();
        await memory.GetManyAsync<string>(["mem:1", "mem:none"]);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "memory" && m.Operation == "GetManyAsync");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "memory" && m.Operation == "GetManyAsync");

        capture.Clear();
        await memory.GetManyAsync<int>(["mem:1"]);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "memory" && m.Operation == "GetManyAsync");

        // Expiration eviction on GetAsync & GetManyAsync
        await memory.SetAsync("mem:exp2", "v2", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(10)));
        clock.Advance(TimeSpan.FromSeconds(15));
        capture.Clear();
        await memory.GetAsync<string>("mem:1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "memory" && m.EvictionReason == "expired");

        capture.Clear();
        await memory.GetManyAsync<string>(["mem:exp2"]);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "memory" && m.EvictionReason == "expired");

        // Fail-safe hit & factory error
        await memory.SetAsync(
            "mem:fs",
            "stale-ok",
            new CacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(5),
                FailSafeMaxStale = TimeSpan.FromSeconds(30)
            });
        clock.Advance(TimeSpan.FromSeconds(10));
        capture.Clear();
        (await memory.GetOrCreateAsync<string>("mem:fs", _ => throw new InvalidOperationException("boom"))).Value.Should().Be("stale-ok");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "memory" && m.Operation == "fail-safe");

        capture.Clear();
        (await memory.GetOrCreateAsync<string>("mem:fail", _ => throw new InvalidOperationException("boom"))).IsFailure.Should().BeTrue();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "memory" && m.ErrorCode == "FACTORY_FAILED");

        // Capacity compaction, expired sweep, explicit, prefix, explicit_bulk, tag, and all span operations
        capture.Clear();
        await memory.SetWithTagsAsync("mem:t1", "v1", ["tag1"]);
        await memory.SetAsync("mem:c2", "v2");
        await memory.SetAsync("mem:c3", "v3");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "memory" && m.EvictionReason == "capacity_compaction");

        await memory.SetManyAsync([new KeyValuePair<string, string>("mem:p1", "vp")]);
        await memory.ExistsAsync("mem:p1");
        await memory.ExpireAsync("mem:p1", TimeSpan.FromSeconds(5));
        await memory.RefreshAsync("mem:p1");
        await memory.RemoveByPrefixAsync("mem:p");
        await memory.SetAsync("mem:r1", "vr1");
        await memory.RemoveAsync("mem:r1");
        await memory.SetAsync("mem:rm1", "vrm1");
        await memory.RemoveManyAsync(["mem:rm1"]);
        await memory.SetWithTagsAsync("mem:tg1", "vtg1", ["tagZ"]);
        await memory.RemoveByTagAsync("tagZ");
        await memory.RemoveByTagsAsync(["tagZ"]);

        await memory.SetAsync("mem:sw1", "vsw", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(2)));
        clock.Advance(TimeSpan.FromSeconds(5));
        memory.RemoveExpiredEntries().Should().BeGreaterThanOrEqualTo(1);

        string[] evictionReasons = ["prefix", "explicit", "explicit_bulk", "tag", "expired_sweep"];
        foreach (var reason in evictionReasons)
        {
            capture.Metrics.Should().Contain(
                m => m.Instrument == "cache.evictions" && m.Provider == "memory" && m.EvictionReason == reason,
                $"expected memory eviction reason '{reason}'");
        }

        string[] expectedOps =
        [
            "set_with_tags", "set", "set_many", "exists", "expire", "refresh",
            "remove_by_prefix", "remove", "remove_many", "remove_by_tag", "remove_by_tags"
        ];
        foreach (var op in expectedOps)
        {
            capture.StoppedActivities.Should().Contain(
                a => a.IsStopped && (string?)a.GetTagItem("cache.provider") == "memory" && (string?)a.GetTagItem("cache.operation") == op,
                $"expected memory span for operation '{op}'");
        }
    }
}
