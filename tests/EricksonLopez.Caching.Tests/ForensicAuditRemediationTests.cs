// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Caching.Tests;

[CollectionDefinition("SequentialTelemetryAndBenchmarks", DisableParallelization = true)]
public sealed class SequentialTelemetryAndBenchmarksFixture;

/// <summary>
/// Deterministic forensic regression tests covering P0/P1/P2 audit findings in EricksonLopez.Caching.
/// </summary>
[Collection("SequentialTelemetryAndBenchmarks")]
public sealed class ForensicAuditRemediationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CACH_TENANT_0001_NullOrWhitespaceTenant_FailsClosedInsteadOfLeakingToDefaultNamespace(string? missingTenant)
    {
        using var inner = new MemoryCacheProvider();
        var sut = new TenantPartitionedCacheProvider(inner, () => missingTenant);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SetAsync("invoice:100", "CONFIDENTIAL"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.GetAsync<string>("invoice:100"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SetWithTagsAsync("invoice:100", "CONFIDENTIAL", ["billing"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RemoveByTagAsync("billing"));
        (await inner.ExistsAsync("default:invoice:100")).Value.Should().BeFalse();
    }

    [Fact]
    public async Task CACH_DI_0001_AddTenantPartitionedCache_WorksInRootSingletonScope_AndSurvivesSubsequentHybridRegistration()
    {
        var ambientTenant = new AsyncLocal<string?> { Value = "acme" };
        var services = new ServiceCollection();
        services.AddMemoryCacheProvider();
        services.AddTenantPartitionedCache(_ => ambientTenant.Value);
        services.AddHybridCache(_ => new MemoryCacheProvider(), _ => new MemoryCacheProvider());

        await using var sp = services.BuildServiceProvider(validateScopes: true);
        // Must resolve from root ServiceProvider without captive-dependency InvalidOperationException
        var rootCache = sp.GetRequiredService<ICacheProvider>();
        rootCache.Should().BeOfType<TenantPartitionedCacheProvider>();

        await rootCache.SetAsync("k1", "acme_secret");
        ambientTenant.Value = "globex";
        (await rootCache.GetAsync<string>("k1")).Value.Should().BeNull();
    }

    [Fact]
    public async Task CACH_HYB_0001_L2ToL1Promotion_AssignsBoundedL1Expiration_NeverRetainsStaleDataIndefinitely()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        using var l1 = new MemoryCacheProvider(clock);
        using var l2 = new MemoryCacheProvider(clock);
        var hybrid = new HybridCacheProvider(l1, l2);

        var tiered = HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10));
        await hybrid.SetAsync("perm:42", "ACTIVE", tiered);

        // Advance 10s: L1 expired, L2 alive -> GetAsync promotes L2 hit back to L1
        clock.Advance(TimeSpan.FromSeconds(10));
        (await hybrid.GetAsync<string>("perm:42")).Value.Should().Be("ACTIVE");

        // Advance 15 minutes: both L2 (10m) and bounded L1 promotion TTL must have expired!
        clock.Advance(TimeSpan.FromMinutes(15));
        (await hybrid.GetAsync<string>("perm:42")).Value.Should().BeNull();
    }

    [Fact]
    public async Task CACH_HYB_0002_And_0003_FailClosedDefaultRemoval_AccurateRemoveBooleans_DisjointRemoveMany_AndArgumentExceptionPropagation()
    {
        using var l1 = new MemoryCacheProvider();
        using var l2 = new MemoryCacheProvider();
        var hybrid = new HybridCacheProvider(l1, l2);

        // 1. Removing nonexistent keys/tags must return false (matching Memory & Redis contracts)
        (await hybrid.RemoveAsync("never_existed")).Value.Should().BeFalse();
        (await hybrid.RemoveByTagAsync("never_existed_tag")).Value.Should().BeFalse();

        // 2. Disjoint RemoveManyAsync across L1 and L2 must not undercount via Math.Max(1, 1)
        await l1.SetAsync("only_l1", "v1");
        await l2.SetAsync("only_l2", "v2");
        (await hybrid.RemoveManyAsync(["only_l1", "only_l2"])).Value.Should().Be(2);

        // 3. Default HybridCacheProvider must fail closed when L2 throws during RemoveAsync
        var throwingL2 = Substitute.For<ITaggedCacheProvider>();
        throwingL2.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new TimeoutException("L2 blip"));
        throwingL2.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new ArgumentException("Reserved key"));

        var defaultHybrid = new HybridCacheProvider(l1, throwingL2);
        (await defaultHybrid.RemoveAsync("revoked_role")).IsFailure.Should().BeTrue();

        // 4. ArgumentException from L2 validation must propagate, never swallowed as L2 network outage
        await Assert.ThrowsAsync<ArgumentException>(() => defaultHybrid.SetAsync("tag:reserved", "evil"));
    }

    [Fact]
    public async Task CACH_MEM_0001_And_0002_ConcurrentMaxCapacityCompactionNeverCrashes_AndDisposeRejectsSubsequentOperations()
    {
        var mem = new MemoryCacheProvider(Options.Create(new MemoryCacheOptions
        {
            MaxCapacity = 400,
            CompactPercentage = 0.25
        }));

        for (var i = 0; i < 399; i++)
        {
            await mem.SetAsync($"seed:{i}", i);
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = Enumerable.Range(0, 32).Select(t => Task.Run(async () =>
        {
            await gate.Task;
            for (var j = 0; j < 40; j++)
            {
                var res = await mem.SetAsync($"storm:{t}:{j}", j);
                res.IsSuccess.Should().BeTrue();
            }
        })).ToArray();

        gate.SetResult();
        await Task.WhenAll(writers);

        mem.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => mem.SetAsync("post_dispose", "bad"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => mem.GetAsync<string>("seed:0"));
    }

    [Fact]
    public async Task CACH_CONC_0001_ConcurrentKeyOverwritesWithDifferentTags_PreserveExactBidirectionalTagIndexConsistency()
    {
        using var mem = new MemoryCacheProvider();
        var keyTagsField = typeof(MemoryCacheProvider).GetField("_keyTags", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var tagKeysField = typeof(MemoryCacheProvider).GetField("_tagKeys", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 16).Select(t => Task.Run(async () =>
        {
            await startGate.Task;
            var tag = $"tag_{t % 4}";
            for (var i = 0; i < 250; i++)
            {
                await mem.SetWithTagsAsync("contested_key", $"v_{t}_{i}", [tag]);
                if (i % 20 == 0)
                {
                    mem.RemoveExpiredEntries();
                }
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        var keyTags = (IDictionary)keyTagsField.GetValue(mem)!;
        var tagKeys = (IDictionary)tagKeysField.GetValue(mem)!;

        var expectedTags = keyTags.Contains("contested_key")
            ? ((IEnumerable<string>)keyTags["contested_key"]!).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var actualBuckets = new HashSet<string>(StringComparer.Ordinal);
        foreach (DictionaryEntry de in tagKeys)
        {
            var bucket = (IDictionary)de.Value!;
            if (bucket.Contains("contested_key"))
            {
                actualBuckets.Add((string)de.Key);
            }
        }

        actualBuckets.Should().BeEquivalentTo(expectedTags);
    }

    [Fact]
    public void CACH_OBS_0001_ActivitySourceVersionMatches200_AndSensitiveKeysAreRedactedByDefault()
    {
        CacheDiagnostics.ActivitySource.Version.Should().Be("2.0.0");

        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = CacheDiagnostics.StartActivity("get", "memory", "user:secret@example.com");
        activity.Should().NotBeNull();
        activity!.GetTagItem("cache.key").Should().NotBe("user:secret@example.com");
    }

    [Fact]
    public async Task CACH_STAMP_0001_ImpatientLeaderCancelling_DoesNotAbortInFlightFactoryForActiveFollower()
    {
        using var mem = new MemoryCacheProvider();
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryInvocations = 0;

        using var leaderCts = new CancellationTokenSource();
        var leaderTask = mem.GetOrCreateAsync("heavy_report", async ct =>
        {
            Interlocked.Increment(ref factoryInvocations);
            factoryEntered.TrySetResult();
            return await releaseFactory.Task.WaitAsync(ct);
        }, cancellationToken: leaderCts.Token);

        await factoryEntered.Task;

        // Patient follower joins single-flight wait BEFORE impatient leader cancels
        var followerTask = mem.GetOrCreateAsync("heavy_report", _ =>
        {
            Interlocked.Increment(ref factoryInvocations);
            return Task.FromResult("duplicate_work");
        });

        await Task.Delay(15);
        leaderCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaderTask);

        // Complete the original flight; follower must receive the result with total factory invocations == 1!
        releaseFactory.SetResult("single_flight_payload");
        var followerResult = await followerTask;
        followerResult.IsSuccess.Should().BeTrue();
        followerResult.Value.Should().Be("single_flight_payload");
        factoryInvocations.Should().Be(1);
    }

    [Fact]
    public async Task CACH_EXP_0003_And_AOT_0001_MemoryOptionsNaNGuard_DefaultExpiration_AndJsonContextSerializer()
    {
        var opts = new MemoryCacheOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.CompactPercentage = double.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.DefaultAbsoluteExpiration = TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.DefaultAbsoluteExpiration = TimeSpan.FromDays(3651));

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        using var mem = new MemoryCacheProvider(new MemoryCacheOptions
        {
            DefaultAbsoluteExpiration = TimeSpan.FromMinutes(2)
        }, clock);

        await mem.SetAsync("auto_exp", "val");
        clock.Advance(TimeSpan.FromMinutes(3));
        (await mem.GetAsync<string>("auto_exp")).Value.Should().BeNull();

        Assert.Throws<ArgumentNullException>(() => new SystemTextJsonCacheSerializer((JsonSerializerContext)null!));

        var aotSerializer = new SystemTextJsonCacheSerializer(ForensicJsonContext.Default);
        var dto = new ForensicSampleDto(99, "AOT-Ready");
        var json = aotSerializer.Serialize(dto);
        aotSerializer.Deserialize<ForensicSampleDto>(json).Should().Be(dto);

        var utf8 = aotSerializer.SerializeToUtf8Bytes(dto);
        aotSerializer.DeserializeFromUtf8Bytes<ForensicSampleDto>(utf8).Should().Be(dto);

        // Unregistered type on JsonSerializerContext must throw deterministic InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => aotSerializer.Serialize(new Uri("https://example.com")));
    }

    [Fact]
    public async Task CACH_API_0001_And_HYB_Branches_DefaultInterfaceFailurePropagation_AndHybridL2NullAndDegradation()
    {
        // 1. Hybrid L2 explicit null / default(int) hit & promotion
        using var l1 = new MemoryCacheProvider();
        using var l2 = new MemoryCacheProvider();
        await l2.SetAsync<string?>("l2_null", null);
        await l2.SetAsync("l2_zero", 0);

        var hybrid = new HybridCacheProvider(l1, l2, failOpenOnRemoval: false, defaultLocalPromotionDuration: TimeSpan.FromSeconds(15));
        (await hybrid.GetAsync<string?>("l2_null")).Value.Should().BeNull();
        (await hybrid.GetOrCreateAsync("l2_zero", _ => Task.FromResult(777))).Value.Should().Be(0);

        // 2. DIM failure propagation on ICacheProvider & ICacheInvalidator
        ICacheProvider failingDim = new FailingMinimalProvider();
        (await failingDim.GetManyAsync<string>(["a"])).IsFailure.Should().BeTrue();
        (await failingDim.SetManyAsync([new KeyValuePair<string, string>("a", "1")])).IsFailure.Should().BeTrue();
        (await failingDim.RemoveManyAsync(["a"])).IsFailure.Should().BeTrue();

        ICacheInvalidator failingInv = new FailingMinimalInvalidator();
        (await failingInv.InvalidateManyAsync(["a"])).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task CoreMutationHardening_TelemetrySpans_IncludeSensitiveKeyTags_AndEvictionCounters()
    {
        var prevFlag = CacheDiagnostics.IncludeSensitiveKeyTags;
        try
        {
            using var keyListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == CacheDiagnostics.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
            };
            ActivitySource.AddActivityListener(keyListener);

            CacheDiagnostics.IncludeSensitiveKeyTags = true;
            CacheDiagnostics.IncludeSensitiveKeyTags.Should().BeTrue();
            using (var rawSpan = CacheDiagnostics.StartActivity("get", "memory", "raw:key"))
            {
                rawSpan!.GetTagItem("cache.key").Should().Be("raw:key");
            }

            CacheDiagnostics.IncludeSensitiveKeyTags = false;
            CacheDiagnostics.IncludeSensitiveKeyTags.Should().BeFalse();
            using (var redSpan = CacheDiagnostics.StartActivity("get", "memory", "raw:key"))
            {
                redSpan!.GetTagItem("cache.key").Should().Be("[redacted]");
            }
        }
        finally
        {
            CacheDiagnostics.IncludeSensitiveKeyTags = prevFlag;
        }

        var spans = new ConcurrentBag<(string Provider, string Operation, string KeyTag)>();
        var evictions = new ConcurrentBag<(string Provider, string Reason, long Count)>();
        var errors = new ConcurrentBag<(string Provider, string Code)>();

        using var actListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => spans.Add((
                a.GetTagItem("cache.provider")?.ToString() ?? "",
                a.GetTagItem("cache.operation")?.ToString() ?? "",
                a.GetTagItem("cache.key")?.ToString() ?? ""))
        };
        ActivitySource.AddActivityListener(actListener);

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == CacheDiagnostics.MeterName)
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            string provider = "", reason = "", code = "";
            foreach (var kv in tags)
            {
                if (kv.Key == "cache.provider") provider = kv.Value?.ToString() ?? "";
                if (kv.Key == "eviction.reason") reason = kv.Value?.ToString() ?? "";
                if (kv.Key == "error.code") code = kv.Value?.ToString() ?? "";
            }

            if (inst.Name == "cache.evictions") evictions.Add((provider, reason, val));
            if (inst.Name == "cache.errors") errors.Add((provider, code));
        });
        meterListener.Start();

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        using var mem = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 10, CompactPercentage = 0.20 }, clock);
        await ExerciseAll14ProviderOpsAsync(mem, clock);

        using var l1 = new MemoryCacheProvider(clock);
        using var l2 = new MemoryCacheProvider(clock);
        var hybrid = new HybridCacheProvider(l1, l2);
        await ExerciseAll14ProviderOpsAsync(hybrid, clock);

        var expectedOps = new[]
        {
            "get", "get_or_create", "set", "set_with_tags", "remove", "remove_by_prefix",
            "exists", "get_many", "set_many", "remove_many", "expire", "refresh", "remove_by_tag", "remove_by_tags"
        };

        spans.Where(s => s.Provider == "memory").Select(s => s.Operation).Should().Contain(expectedOps);
        spans.Where(s => s.Provider == "hybrid").Select(s => s.Operation).Should().Contain(expectedOps);

        evictions.Where(e => e.Provider == "memory" && e.Reason == "prefix").Sum(e => e.Count).Should().BeGreaterThanOrEqualTo(2);
        evictions.Where(e => e.Provider == "memory" && e.Reason == "explicit_bulk").Sum(e => e.Count).Should().BeGreaterThanOrEqualTo(2);
        evictions.Where(e => e.Provider == "memory" && e.Reason == "tag").Sum(e => e.Count).Should().BeGreaterThanOrEqualTo(2);
        evictions.Where(e => e.Provider == "memory" && e.Reason == "explicit").Sum(e => e.Count).Should().BeGreaterThanOrEqualTo(1);

        // Trigger expired sweep and capacity compaction eviction metrics explicitly
        await mem.SetAsync("exp_sweep:1", "v", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(1)));
        clock.Advance(TimeSpan.FromSeconds(5));
        mem.RemoveExpiredEntries().Should().BeGreaterThanOrEqualTo(1);
        evictions.Where(e => e.Provider == "memory" && e.Reason == "expired_sweep").Sum(e => e.Count).Should().BeGreaterThanOrEqualTo(1);

        for (var i = 0; i < 15; i++)
        {
            await mem.SetAsync($"cap:{i}", i);
        }

        evictions.Where(e => e.Provider == "memory" && e.Reason == "capacity_compaction").Sum(e => e.Count).Should().BeGreaterThanOrEqualTo(2);
    }

    private static async Task ExerciseAll14ProviderOpsAsync(ITaggedCacheProvider provider, FakeTimeProvider clock)
    {
        await provider.SetAsync("op:1", "v1", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        await provider.GetAsync<string>("op:1");
        await provider.GetOrCreateAsync("op:2", _ => Task.FromResult("v2"));
        await provider.ExistsAsync("op:1");
        await provider.ExpireAsync("op:1", TimeSpan.FromMinutes(4));
        await provider.RefreshAsync("op:1");
        await provider.RemoveAsync("op:1");

        await provider.SetManyAsync([new KeyValuePair<string, string>("bm:1", "1"), new KeyValuePair<string, string>("bm:2", "2")]);
        await provider.GetManyAsync<string>(["bm:1", "bm:2"]);
        await provider.RemoveManyAsync(["bm:1", "bm:2"]);

        await provider.SetAsync("pf:1", "1");
        await provider.SetAsync("pf:2", "2");
        await provider.RemoveByPrefixAsync("pf:");

        await provider.SetWithTagsAsync("tg:1", "1", ["t_ev"]);
        await provider.SetWithTagsAsync("tg:2", "2", ["t_ev"]);
        await provider.RemoveByTagAsync("t_ev");
        await provider.RemoveByTagsAsync(["t_ev2"]);
        _ = clock;
    }

    [Fact]
    public async Task CoreMutationHardening_PostDisposeAllMethods_PreCancelledTokens_TimerFlow_AndContracts()
    {
        // 1. ExecutionContext flow suppression in constructor (both normal and already-suppressed)
        var ambient = new AsyncLocal<string?> { Value = "secret-flow" };
        var timerClock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        using (var timerMem = new MemoryCacheProvider(new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromSeconds(10) }, timerClock))
        {
            ExecutionContext.IsFlowSuppressed().Should().BeFalse();
            await timerMem.SetWithTagsAsync("t_exp", "val", ["tag_clean"], CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(5)));
            timerClock.Advance(TimeSpan.FromSeconds(12));
            (await timerMem.ExistsAsync("t_exp")).Value.Should().BeFalse();
            timerMem.Dispose();
            // Timer tick after Dispose must be a safe no-op
            timerClock.Advance(TimeSpan.FromSeconds(12));
        }

        using (ExecutionContext.SuppressFlow())
        {
            using var alreadySuppressedMem = new MemoryCacheProvider(new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromSeconds(10) }, timerClock);
            ExecutionContext.IsFlowSuppressed().Should().BeTrue();
        }
        _ = ambient.Value;

        // 2. Post-Dispose ObjectDisposedException across all 15 methods + cleared dictionaries + idempotent 2nd Dispose
        var dispMem = new MemoryCacheProvider();
        await dispMem.SetWithTagsAsync("d1", "v1", ["dt1"]);
        dispMem.Dispose();
        dispMem.Dispose();

        var entriesField = typeof(MemoryCacheProvider).GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var tagKeysField = typeof(MemoryCacheProvider).GetField("_tagKeys", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var keyTagsField = typeof(MemoryCacheProvider).GetField("_keyTags", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((ICollection)entriesField.GetValue(dispMem)!).Count.Should().Be(0);
        ((ICollection)tagKeysField.GetValue(dispMem)!).Count.Should().Be(0);
        ((ICollection)keyTagsField.GetValue(dispMem)!).Count.Should().Be(0);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.GetAsync<string>("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.GetOrCreateAsync("k", _ => Task.FromResult("v")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.SetAsync("k", "v"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.SetWithTagsAsync("k", "v", ["t"]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.RemoveAsync("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.RemoveByPrefixAsync("p:"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.ExistsAsync("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.GetManyAsync<string>(["k"]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.SetManyAsync([new KeyValuePair<string, string>("k", "v")]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.RemoveManyAsync(["k"]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.ExpireAsync("k", TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.RefreshAsync("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.RemoveByTagAsync("t"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispMem.RemoveByTagsAsync(["t"]));
        Assert.Throws<ObjectDisposedException>(() => dispMem.RemoveExpiredEntries());

        // 3. Pre-cancelled tokens + mid-loop SetManyAsync cancellation + single-caller GetOrCreate cancellation
        using var activeMem = new MemoryCacheProvider(timerClock);
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.GetOrCreateAsync("k", _ => Task.FromResult("v"), cancellationToken: cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.SetWithTagsAsync("k", "v", ["t"], cancellationToken: cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.RemoveByPrefixAsync("p:", cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.GetManyAsync<string>(["k"], cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.SetManyAsync([new KeyValuePair<string, string>("k", "v")], cancellationToken: cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.RemoveManyAsync(["k"], cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.ExpireAsync("k", TimeSpan.FromMinutes(1), cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.RefreshAsync("k", cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.RemoveByTagAsync("t", cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeMem.RemoveByTagsAsync(["t"], cancelledCts.Token));

        // Single-caller cancellation inside GetOrCreateAsync must propagate to flightCts.Token!
        using var singleFlightCts = new CancellationTokenSource();
        var innerObservedCancel = false;
        var singleCancelTask = activeMem.GetOrCreateAsync<string>("single_cancel", async flightCt =>
        {
            singleFlightCts.Cancel();
            try
            {
                await Task.Delay(5000, flightCt);
            }
            catch (OperationCanceledException)
            {
                innerObservedCancel = flightCt.IsCancellationRequested;
                throw;
            }

            return "never";
        }, cancellationToken: singleFlightCts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => singleCancelTask);
        innerObservedCancel.Should().BeTrue();

        // SetWithTagsAsync preserving HybridCacheEntryOptions.LocalCacheDuration & GetManyAsync expired eviction
        await activeMem.SetWithTagsAsync("hyb_mem", "hv", ["ht"], HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(5)));
        await activeMem.SetAsync("gm_exp", "old", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(2)));
        (await activeMem.ExpireAsync("hyb_mem", CacheEntryOptions.MaxAllowedDuration)).Value.Should().BeTrue();
        (await activeMem.ExpireAsync("hyb_mem", CacheEntryOptions.MaxAllowedDuration.Add(TimeSpan.FromSeconds(1)))).IsFailure.Should().BeTrue();

        await activeMem.SetWithTagsAsync("hyb_short", "sv", ["ht2"], HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5)));
        timerClock.Advance(TimeSpan.FromSeconds(3));
        (await activeMem.GetAsync<string>("hyb_short")).Value.Should().BeNull();
        var gmRes = await activeMem.GetManyAsync<string>(["", "gm_exp"]);
        gmRes.Value.Should().BeEmpty();

        // Fail-safe stale null reference value
        await activeMem.SetAsync<string?>("stale_null", null, CacheEntryOptions.FromAbsoluteWithFailSafe(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5)));
        timerClock.Advance(TimeSpan.FromSeconds(3));
        var staleNullRes = await activeMem.GetOrCreateAsync<string?>("stale_null", _ => throw new InvalidOperationException("origin down"));
        staleNullRes.IsSuccess.Should().BeTrue();
        staleNullRes.Value.Should().BeNull();

        // 4. Exception messages, boundary == MaxAllowedDuration, JsonContext unregistered methods, Tenant ClearCurrentTenantAsync, DI & DIMs
        Assert.Throws<ArgumentOutOfRangeException>(() => CacheEntryOptions.FromAbsolute(TimeSpan.Zero)).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => CacheEntryOptions.FromAbsolute(CacheEntryOptions.MaxAllowedDuration.Add(TimeSpan.FromDays(1)))).Message.Should().NotBeEmpty();

        var mOpts = new MemoryCacheOptions { DefaultAbsoluteExpiration = CacheEntryOptions.MaxAllowedDuration };
        mOpts.DefaultAbsoluteExpiration.Should().Be(CacheEntryOptions.MaxAllowedDuration);
        Assert.Throws<ArgumentOutOfRangeException>(() => mOpts.MaxCapacity = 0).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => mOpts.ExpirationScanFrequency = TimeSpan.Zero).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => mOpts.DefaultAbsoluteExpiration = CacheEntryOptions.MaxAllowedDuration.Add(TimeSpan.FromSeconds(1))).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => mOpts.CompactPercentage = 0.99).Message.Should().NotBeEmpty();

        var aotSer = new SystemTextJsonCacheSerializer(ForensicJsonContext.Default);
        Assert.Throws<InvalidOperationException>(() => aotSer.Serialize(new Uri("https://x.test"))).Message.Should().NotBeEmpty();
        Assert.Throws<InvalidOperationException>(() => aotSer.Deserialize<Uri>("\"https://x.test\"")).Message.Should().NotBeEmpty();
        Assert.Throws<InvalidOperationException>(() => aotSer.SerializeToUtf8Bytes(new Uri("https://x.test"))).Message.Should().NotBeEmpty();
        Assert.Throws<InvalidOperationException>(() => aotSer.DeserializeFromUtf8Bytes<Uri>("\"https://x.test\""u8.ToArray())).Message.Should().NotBeEmpty();

        string? tenantName = null;
        var tenantProv = new TenantPartitionedCacheProvider(activeMem, () => tenantName);
        (await Assert.ThrowsAsync<InvalidOperationException>(() => tenantProv.GetAsync<string>("k"))).Message.Should().NotBeEmpty();
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenantProv.SetManyAsync<string>(null!));

        tenantName = "t_clear_a";
        await tenantProv.SetAsync("k1", "a1");
        tenantName = "t_clear_b";
        await tenantProv.SetAsync("k1", "b1");
        tenantName = "t_clear_a";
        (await tenantProv.ClearCurrentTenantAsync()).Value.Should().BeTrue();
        (await tenantProv.GetAsync<string>("k1")).Value.Should().BeNull();
        tenantName = "t_clear_b";
        (await tenantProv.GetAsync<string>("k1")).Value.Should().Be("b1");

        // DI boundary & duplicate marker removal
        Assert.Throws<ArgumentNullException>(() => CachingServiceCollectionExtensions.ReapplyTenantPartitionIfConfigured(null!));
        var di = new ServiceCollection();
        di.AddSingleton<MemoryCacheProvider>();
        di.AddTenantPartitionedCache(_ => "first");
        di.AddTenantPartitionedCache(_ => "second");
        di.Count(d => d.ServiceType.Name == "TenantResolverMarker").Should().Be(1);

        // DIMs: null, cancelled, empty-key skip, cached null in GetManyAsync, partial RemoveManyAsync count
        ICacheProvider spyDim = new StrictEmptyRejectingDimProvider();
        await spyDim.SetAsync("present", "val");
        await spyDim.SetAsync<string?>("null_key", null);
        var dimMany = await spyDim.GetManyAsync<string?>(["", "present", "null_key", "missing"]);
        dimMany.Value.Should().HaveCount(2);
        dimMany.Value["null_key"].Should().BeNull();
        (await spyDim.RemoveManyAsync(["", "present", "missing"])).Value.Should().Be(1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => spyDim.GetManyAsync<string>(["present"], cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => spyDim.SetManyAsync([new KeyValuePair<string, string>("a", "b")], cancellationToken: cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => spyDim.RemoveManyAsync(["present"], cancelledCts.Token));

        ICacheInvalidator dimInv = new FailingMinimalInvalidator();
        await Assert.ThrowsAsync<ArgumentNullException>(() => dimInv.InvalidateManyAsync(null!));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dimInv.InvalidateManyAsync(["k"], cancelledCts.Token));
    }

    [Fact]
    public async Task CoreMutationHardening_HybridEdgeCases_PromotionTtl_FalseReturns_AndL2FaultShortCircuits()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        using var l1 = new MemoryCacheProvider(clock);
        using var l2 = new MemoryCacheProvider(clock);

        // Custom 2-second promotion TTL must expire after 3s (proving defaultLocalPromotionDuration override works!)
        var customHybrid = new HybridCacheProvider(l1, l2, failOpenOnRemoval: false, defaultLocalPromotionDuration: TimeSpan.FromSeconds(2));
        await l2.SetAsync("promo_short", "v_l2", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(4)));
        (await customHybrid.GetAsync<string>("promo_short")).Value.Should().Be("v_l2");
        (await l1.ExistsAsync("promo_short")).Value.Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(3));
        (await l1.ExistsAsync("promo_short")).Value.Should().BeFalse();

        // Pre-cancelled tokens and null guards on Hybrid bulk/TTL methods
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => customHybrid.GetManyAsync<string>(["k"], cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => customHybrid.SetManyAsync([new KeyValuePair<string, string>("k", "v")], cancellationToken: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => customHybrid.RemoveManyAsync(["k"], cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => customHybrid.ExpireAsync("k", TimeSpan.FromMinutes(1), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => customHybrid.RefreshAsync("k", cts.Token));
        (await customHybrid.RemoveManyAsync(["", ""])).Value.Should().Be(0);

        // L2 fault during GetOrCreateAsync inside lock (GetOrCreateAsync throwing & returning Failure) must short-circuit SetAsync!
        var mockL1 = Substitute.For<ITaggedCacheProvider>();
        var mockL2 = Substitute.For<ITaggedCacheProvider>();
        mockL1.GetAsync<string>(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        mockL1.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mockL1.GetOrCreateAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<Func<CancellationToken, Task<string>>>(1)(ci.ArgAt<CancellationToken>(3)).ContinueWith(t => Result<string>.Success(t.Result)));

        mockL2.GetAsync<string>("goc_throw", Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        mockL2.ExistsAsync("goc_throw", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mockL2.GetOrCreateAsync("goc_throw", Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<string>>>(_ => throw new TimeoutException("L2 lock timeout"));

        var hMock = new HybridCacheProvider(mockL1, mockL2);
        (await hMock.GetOrCreateAsync("goc_throw", _ => Task.FromResult("from_origin"))).Value.Should().Be("from_origin");
        await mockL2.DidNotReceive().SetAsync("goc_throw", Arg.Any<string>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>());

        mockL2.GetAsync<string>("goc_fail", Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        mockL2.ExistsAsync("goc_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mockL2.GetOrCreateAsync("goc_fail", Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string>.Failure(new Error("Cache.Redis.ConnectionFailed", "Down")));
        (await hMock.GetOrCreateAsync("goc_fail", _ => Task.FromResult("from_origin_2"))).Value.Should().Be("from_origin_2");
        await mockL2.DidNotReceive().SetAsync("goc_fail", Arg.Any<string>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>());

        // TryReadL2Async: l2Exists Failure, and l2Exists true + l2Reread throwing/failing
        mockL2.GetAsync<string?>("ex_fail", Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        mockL2.ExistsAsync("ex_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Failure(new Error("Cache.Redis.ConnectionFailed", "Down")));
        (await hMock.GetAsync<string?>("ex_fail")).Value.Should().BeNull();

        var rereadCount = 0;
        mockL2.GetAsync<string?>("reread_throw", Arg.Any<CancellationToken>())
            .Returns(_ => ++rereadCount == 1 ? Task.FromResult(Result<string?>.Success(null)) : throw new TimeoutException("reread lost"));
        mockL2.ExistsAsync("reread_throw", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        (await hMock.GetAsync<string?>("reread_throw")).Value.Should().BeNull();

        // False-return accuracy across SetWithTagsAsync, RemoveByPrefixAsync, SetManyAsync, RefreshAsync (including L1 Failure), RemoveByTagAsync (asymmetric tagged tiers), and RemoveManyAsync overlap failure
        mockL1.SetWithTagsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(false));
        mockL2.SetWithTagsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(false));
        (await hMock.SetWithTagsAsync("swt_f", "v", ["t"])).Value.Should().BeFalse();

        mockL1.RemoveByPrefixAsync("p_f", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mockL2.RemoveByPrefixAsync("p_f", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        (await hMock.RemoveByPrefixAsync("p_f")).Value.Should().BeFalse();

        mockL1.SetManyAsync(Arg.Any<IEnumerable<KeyValuePair<string, string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(false));
        mockL2.SetManyAsync(Arg.Any<IEnumerable<KeyValuePair<string, string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(false));
        (await hMock.SetManyAsync([new KeyValuePair<string, string>("sm_f", "v")])).Value.Should().BeFalse();

        mockL1.RefreshAsync("ref_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Failure(new Error("L1.Fail", "Fail")));
        mockL2.RefreshAsync("ref_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        (await hMock.RefreshAsync("ref_fail")).IsFailure.Should().BeTrue();

        // Asymmetric tagged providers (L1 untagged, L2 tagged)
        var untaggedOnlyL1 = Substitute.For<ICacheProvider>();
        var asymHybrid = new HybridCacheProvider(untaggedOnlyL1, mockL2);
        mockL2.RemoveByTagAsync("only_l2_tag", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        (await asymHybrid.RemoveByTagAsync("only_l2_tag")).Value.Should().BeTrue();
        mockL2.RemoveByTagAsync("only_l2_miss", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        (await asymHybrid.RemoveByTagAsync("only_l2_miss")).Value.Should().BeFalse();

        // RemoveManyAsync overlap failure when L1 removed key1 and L2 failed on overlap batch
        mockL1.RemoveAsync("ov1", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        mockL1.RemoveAsync("ov2", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mockL2.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result<long>.Failure(new Error("Cache.Redis.ConnectionFailed", "Down")));
        (await hMock.RemoveManyAsync(["ov1", "ov2"])).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task CoreMutationHardening_OptionsMessages_TelemetrySensitiveTags_AndGuardInvariants()
    {
        // 1. Exact exception message substrings for CacheEntryOptions & MemoryCacheOptions
        Assert.Throws<ArgumentOutOfRangeException>(() => CacheEntryOptions.FromAbsolute(TimeSpan.Zero))
            .Message.Should().Contain("Duration must be strictly positive.");
        Assert.Throws<ArgumentOutOfRangeException>(() => CacheEntryOptions.FromAbsolute(TimeSpan.FromDays(3651)))
            .Message.Should().Contain("Duration cannot exceed 3650 days.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryCacheOptions { MaxCapacity = 0 })
            .Message.Should().Contain("MaxCapacity must be strictly positive.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.Zero })
            .Message.Should().Contain("ExpirationScanFrequency must be strictly positive.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryCacheOptions { DefaultAbsoluteExpiration = TimeSpan.Zero })
            .Message.Should().Contain("DefaultAbsoluteExpiration must be strictly positive");
        Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryCacheOptions { CompactPercentage = 0.01 })
            .Message.Should().Contain("CompactPercentage must be between 0.05 and 0.50.");

        // 2. CachingServiceCollectionExtensions null guards, Scoped lifetime preservation & index-0 marker replacement
        Assert.Throws<ArgumentNullException>(() => CachingServiceCollectionExtensions.AddHybridCache(null!, _ => null!, _ => null!));
        Assert.Throws<ArgumentNullException>(() => CachingServiceCollectionExtensions.AddTenantPartitionedCache(null!, _ => "t1"));
        Assert.Throws<ArgumentNullException>(() => CachingServiceCollectionExtensions.ReapplyTenantPartitionIfConfigured(null!));

        var scopedDi = new ServiceCollection();
        scopedDi.AddScoped<MemoryCacheProvider>();
        scopedDi.AddScoped<ICacheProvider>(sp => sp.GetRequiredService<MemoryCacheProvider>());
        scopedDi.AddTenantPartitionedCache(_ => "scoped_tenant");
        scopedDi.Last(d => d.ServiceType == typeof(ICacheProvider)).Lifetime.Should().Be(ServiceLifetime.Scoped);

        var indexZeroDi = new ServiceCollection();
        indexZeroDi.AddTenantPartitionedCache(_ => "first_at_zero");
        indexZeroDi.AddSingleton<MemoryCacheProvider>();
        indexZeroDi.AddTenantPartitionedCache(_ => "second_replaces_zero");
        indexZeroDi.Count(d => d.ServiceType.Name == "TenantResolverMarker").Should().Be(1);

        // 3. DIM SetManyAsync false-return propagation & TenantPartitionedCacheProvider.SetManyAsync null guard
        ICacheProvider dimSpy = new StrictEmptyRejectingDimProvider();
        (await dimSpy.SetManyAsync([
            new KeyValuePair<string, string>("ok", "1"),
            new KeyValuePair<string, string>("reject_me", "2")
        ])).Value.Should().BeFalse();

        using var memForTenant = new MemoryCacheProvider();
        var tenantProv = new TenantPartitionedCacheProvider(memForTenant, () => "t1");
        await Assert.ThrowsAsync<ArgumentNullException>(() => tenantProv.SetManyAsync<string>(null!));

        // 4. ActivityListener with IncludeSensitiveKeyTags = true: verifies "multiple" tags, null key omission, and pre-activity null guards
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => activities.Enqueue(a),
        };
        ActivitySource.AddActivityListener(listener);

        var prevSensitive = CacheDiagnostics.IncludeSensitiveKeyTags;
        try
        {
            CacheDiagnostics.IncludeSensitiveKeyTags = true;

            using (var rawSpan = CacheDiagnostics.StartActivity("flush", "memory", key: "raw_key"))
            {
                rawSpan.Should().NotBeNull();
                rawSpan!.GetTagItem("cache.key").Should().Be("raw_key");
            }

            using var mem = new MemoryCacheProvider();
            using var l2 = new MemoryCacheProvider();
            var hybrid = new HybridCacheProvider(mem, l2);

            await mem.SetManyAsync([new KeyValuePair<string, string>("bk1", "v1")]);
            await mem.GetManyAsync<string>(["bk1"]);
            await mem.RemoveManyAsync(["bk1"]);
            await mem.RemoveByTagsAsync(["bt1"]);

            await hybrid.SetManyAsync([new KeyValuePair<string, string>("hbk1", "v1")]);
            await hybrid.GetManyAsync<string>(["hbk1"]);
            await hybrid.RemoveManyAsync(["hbk1"]);
            await hybrid.RemoveByTagsAsync(["hbt1"]);

            var recorded = activities.ToArray();
            foreach (var op in new[] { "get_many", "set_many", "remove_many", "remove_by_tags" })
            {
                recorded.Should().Contain(a =>
                    Equals(a.GetTagItem("cache.provider"), "memory") &&
                    Equals(a.GetTagItem("cache.operation"), op) &&
                    Equals(a.GetTagItem("cache.key"), "multiple"));
                recorded.Should().Contain(a =>
                    Equals(a.GetTagItem("cache.provider"), "hybrid") &&
                    Equals(a.GetTagItem("cache.operation"), op) &&
                    Equals(a.GetTagItem("cache.key"), "multiple"));
            }

            // Null guards MUST fire BEFORE StartActivity creates any span
            while (activities.TryDequeue(out _))
            {
            }

            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.GetAsync<string>(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.GetOrCreateAsync(null!, _ => Task.FromResult("x")));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.SetAsync(null!, "x"));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.SetWithTagsAsync(null!, "x", ["t"]));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.SetWithTagsAsync("k", "x", null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.RemoveAsync(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.ExistsAsync(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.GetManyAsync<string>(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.SetManyAsync<string>(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.RemoveManyAsync(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.ExpireAsync(null!, TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAsync<ArgumentNullException>(() => mem.RefreshAsync(null!));

            await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.SetWithTagsAsync("k", "x", null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.ExistsAsync(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.GetManyAsync<string>(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.SetManyAsync<string>(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.RemoveManyAsync(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.ExpireAsync(null!, TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.RefreshAsync(null!));

            activities.Should().BeEmpty();
        }
        finally
        {
            CacheDiagnostics.IncludeSensitiveKeyTags = prevSensitive;
        }
    }

    [Fact]
    public async Task CoreMutationHardening_MemoryLifecycle_LazyEviction_Compaction_AndHybridMockBoundaries()
    {
        // 1. Empty batch/tag calls on disposed and pre-cancelled MemoryCacheProvider
        var memDisposed = new MemoryCacheProvider();
        await memDisposed.SetAsync("pre_disp", "v");
        var entriesField = typeof(MemoryCacheProvider).GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var tagKeysField = typeof(MemoryCacheProvider).GetField("_tagKeys", BindingFlags.NonPublic | BindingFlags.Instance)!;

        memDisposed.Dispose();
        ((ICollection)entriesField.GetValue(memDisposed)!).Count.Should().Be(0);
        memDisposed.Dispose(); // Idempotent 2nd dispose

        await Assert.ThrowsAsync<ObjectDisposedException>(() => memDisposed.SetWithTagsAsync("k", "v", []));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memDisposed.SetManyAsync<string>([]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => memDisposed.RemoveByTagsAsync([]));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var memLive = new MemoryCacheProvider();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memLive.GetOrCreateAsync("k", _ => Task.FromResult("v"), cancellationToken: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memLive.SetWithTagsAsync("k", "v", [], cancellationToken: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memLive.SetManyAsync<string>([], cancellationToken: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memLive.RemoveByTagsAsync([], cancelled.Token));

        // Mid-iteration cancellation inside SetManyAsync
        using var midCancelCts = new CancellationTokenSource();
        IEnumerable<KeyValuePair<string, string>> YieldThenCancel()
        {
            yield return new KeyValuePair<string, string>("first", "1");
            midCancelCts.Cancel();
            yield return new KeyValuePair<string, string>("second", "2");
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memLive.SetManyAsync(YieldThenCancel(), cancellationToken: midCancelCts.Token));

        // 2. Real background timer sweep & clean disposal
        using (var timerMem = new MemoryCacheProvider(Options.Create(new MemoryCacheOptions
        {
            ExpirationScanFrequency = TimeSpan.FromMilliseconds(20),
        })))
        {
            await timerMem.SetAsync("ephemeral", "v", CacheEntryOptions.FromAbsolute(TimeSpan.FromMilliseconds(5)));
            var sw = Stopwatch.StartNew();
            while (((ICollection)entriesField.GetValue(timerMem)!).Count > 0 && sw.ElapsedMilliseconds < 1500)
            {
                await Task.Delay(15);
            }

            ((ICollection)entriesField.GetValue(timerMem)!).Count.Should().Be(0);
        }

        // 3. Lazy expiration physical removal vs stale-window retention in GetAsync & GetManyAsync, plus tag index cleanup
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        using var memClock = new MemoryCacheProvider(clock);
        var entriesDict = (ICollection)entriesField.GetValue(memClock)!;
        var tagKeysDict = (ICollection)tagKeysField.GetValue(memClock)!;

        await memClock.SetWithTagsAsync("lazy_g", "v", ["tg_lazy"], CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(2)));
        clock.Advance(TimeSpan.FromSeconds(3));
        (await memClock.GetAsync<string>("lazy_g")).Value.Should().BeNull();
        entriesDict.Count.Should().Be(0);
        tagKeysDict.Count.Should().Be(0);

        await memClock.SetAsync("stale_g", "v", new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(2),
            FailSafeMaxStale = TimeSpan.FromSeconds(20),
        });
        clock.Advance(TimeSpan.FromSeconds(3));
        (await memClock.GetAsync<string>("stale_g")).Value.Should().BeNull();
        entriesDict.Count.Should().Be(1);
        await memClock.RemoveAsync("stale_g");

        await memClock.SetWithTagsAsync("lazy_gm", "v", ["tg_gm"], CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(2)));
        clock.Advance(TimeSpan.FromSeconds(3));
        (await memClock.GetManyAsync<string>(["", "lazy_gm"])).Value.Should().BeEmpty();
        entriesDict.Count.Should().Be(0);
        tagKeysDict.Count.Should().Be(0);

        await memClock.SetAsync("stale_gm", "v", new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(2),
            FailSafeMaxStale = TimeSpan.FromSeconds(20),
        });
        clock.Advance(TimeSpan.FromSeconds(3));
        (await memClock.GetManyAsync<string>(["stale_gm"])).Value.Should().BeEmpty();
        entriesDict.Count.Should().Be(1);
        (await memClock.RemoveManyAsync(["", "stale_gm"])).Value.Should().Be(1);

        // SetWithTagsAsync HybridCacheEntryOptions fallback when LocalCacheDuration is null
        await memClock.SetWithTagsAsync("hyb_fallback", "v", ["tf"], new HybridCacheEntryOptions
        {
            LocalCacheDuration = null,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(4),
        });
        clock.Advance(TimeSpan.FromSeconds(5));
        (await memClock.ExistsAsync("hyb_fallback")).Value.Should().BeFalse();
        memClock.RemoveExpiredEntries();
        tagKeysDict.Count.Should().Be(0);

        // RemoveByTagAsync true then false, and RemoveByPrefixAsync count accuracy
        await memClock.SetWithTagsAsync("rt_k", "v", ["rt_once"]);
        (await memClock.RemoveByTagAsync("rt_once")).Value.Should().BeTrue();
        tagKeysDict.Count.Should().Be(0);
        (await memClock.RemoveByTagAsync("rt_once")).Value.Should().BeFalse();

        await memClock.SetAsync("pfx:1", "v1");
        await memClock.SetAsync("other:1", "v2");
        await memClock.RemoveByPrefixAsync("pfx:");
        (await memClock.ExistsAsync("pfx:1")).Value.Should().BeFalse();
        (await memClock.ExistsAsync("other:1")).Value.Should().BeTrue();

        // 4. CompactIfNeeded: expired sweep dropping below MaxCapacity skips capacity eviction, and _isCompacting resets for subsequent compactions
        long compactionEvictions = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == CacheDiagnostics.MeterName && inst.Name == "cache.evictions")
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, m, tags, _) =>
        {
            foreach (var t in tags)
            {
                if (t.Key == "eviction.reason" && Equals(t.Value, "capacity_compaction"))
                {
                    Interlocked.Add(ref compactionEvictions, m);
                }
            }
        });
        meterListener.Start();

        using var capMem = new MemoryCacheProvider(
            Options.Create(new MemoryCacheOptions { MaxCapacity = 2, CompactPercentage = 0.50 }),
            clock);
        await capMem.SetAsync("exp1", "1", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(2)));
        await capMem.SetAsync("exp2", "2", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(2)));
        clock.Advance(TimeSpan.FromSeconds(3));

        // 3rd insert triggers CompactIfNeeded, but RemoveExpiredEntries drops count to 0 < 2 -> NO capacity_compaction!
        await capMem.SetAsync("live1", "1", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));
        Interlocked.Read(ref compactionEvictions).Should().Be(0);

        clock.Advance(TimeSpan.FromSeconds(1));
        await capMem.SetAsync("live2", "2", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));
        clock.Advance(TimeSpan.FromSeconds(1));
        await capMem.SetAsync("live3", "3", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10))); // 1st real compaction
        Interlocked.Read(ref compactionEvictions).Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        await capMem.SetAsync("live4", "4", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10))); // 2nd real compaction (proves _isCompacting reset to 0!)
        Interlocked.Read(ref compactionEvictions).Should().Be(2);

        // 5. HybridCacheProvider mock boundary checks (cancelled tokens on mock-backed hybrid, GetMany/RemoveMany short-circuits, L2 fault probes, Expire/Refresh/RemoveByTag false defaults)
        var mL1 = Substitute.For<ITaggedCacheProvider>();
        var mL2 = Substitute.For<ITaggedCacheProvider>();
        var hm = new HybridCacheProvider(mL1, mL2);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hm.GetManyAsync<string>(["k"], cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hm.SetManyAsync([new KeyValuePair<string, string>("k", "v")], cancellationToken: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hm.RemoveManyAsync(["k"], cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hm.ExpireAsync("k", TimeSpan.FromSeconds(5), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hm.RefreshAsync("k", cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hm.RemoveByTagsAsync([], cancelled.Token));

        // GetOrCreateAsync L2 hit promotes to L1 and does not call factory
        mL1.GetAsync<string>("l2_hit_goc", Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        mL1.ExistsAsync("l2_hit_goc", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mL2.GetAsync<string>("l2_hit_goc", Arg.Any<CancellationToken>()).Returns(Result<string?>.Success("from_l2"));
        (await hm.GetOrCreateAsync<string>("l2_hit_goc", _ => throw new InvalidOperationException("Must not invoke factory"))).Value.Should().Be("from_l2");
        await mL1.Received(1).SetAsync("l2_hit_goc", "from_l2", Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>());

        // GetManyAsync: all hit L1 -> L2 never called; L2 empty -> L1.SetManyAsync never called; L2 Failure -> returns L1 hits cleanly
        mL1.GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyDictionary<string, string>>.Success(new Dictionary<string, string> { ["k1"] = "v1" }));
        (await hm.GetManyAsync<string>(["k1"])).Value.Should().ContainKey("k1");
        await mL2.DidNotReceive().GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());

        mL2.GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyDictionary<string, string>>.Success(new Dictionary<string, string>()));
        (await hm.GetManyAsync<string>(["k1", "k2"])).Value.Should().HaveCount(1);
        await mL1.DidNotReceive().SetManyAsync(Arg.Any<IEnumerable<KeyValuePair<string, string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>());

        mL2.GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyDictionary<string, string>>.Failure(new Error("L2.Down", "Down")));
        (await hm.GetManyAsync<string>(["k1", "k2"])).Value.Should().HaveCount(1);

        // RemoveManyAsync: empty short-circuit; L1-only batch; L2-only batch
        mL1.ClearReceivedCalls();
        mL2.ClearReceivedCalls();
        (await hm.RemoveManyAsync([])).Value.Should().Be(0);
        await mL1.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await mL2.DidNotReceive().RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());

        mL1.RemoveAsync("only_l2", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mL2.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Success(1));
        (await hm.RemoveManyAsync(["only_l2"])).Value.Should().Be(1);
        await mL2.Received(1).RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());

        mL2.ClearReceivedCalls();
        mL1.RemoveAsync("only_l1", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        mL2.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Success(0));
        (await hm.RemoveManyAsync(["only_l1"])).Value.Should().Be(1);
        await mL2.Received(1).RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>());

        // ExpireAsync & RefreshAsync when L2 throws and L1 returns false -> false (NOT true!)
        mL2.ExpireAsync("exp_t", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new TimeoutException("down"));
        mL1.ExpireAsync("exp_t", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        (await hm.ExpireAsync("exp_t", TimeSpan.FromMinutes(1))).Value.Should().BeFalse();

        mL2.RefreshAsync("ref_t", Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new TimeoutException("down"));
        mL1.RefreshAsync("ref_t", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        (await hm.RefreshAsync("ref_t")).Value.Should().BeFalse();

        // RemoveByTagAsync when L2 is untagged and L1 returns false -> false
        var untaggedL2 = Substitute.For<ICacheProvider>();
        var hUntaggedL2 = new HybridCacheProvider(mL1, untaggedL2);
        mL1.RemoveByTagAsync("miss_tag", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        (await hUntaggedL2.RemoveByTagAsync("miss_tag")).Value.Should().BeFalse();

        // TryReadL1Async reread failure fallback & TryReadL2Async value-type default reread + all 4 L2 fault short-circuits in GetOrCreateAsync
        var l1Calls = 0;
        mL1.GetAsync<int>("l1_reread_fail", Arg.Any<CancellationToken>())
            .Returns(_ => ++l1Calls == 1 ? Result<int>.Success(0) : Result<int>.Failure(new Error("L1.Err", "Err")));
        mL1.ExistsAsync("l1_reread_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        (await hm.GetAsync<int>("l1_reread_fail")).Value.Should().Be(0);

        var l2IntCalls = 0;
        mL1.GetAsync<int>("l2_reread_val", Arg.Any<CancellationToken>()).Returns(Result<int>.Success(0));
        mL1.ExistsAsync("l2_reread_val", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mL2.GetAsync<int>("l2_reread_val", Arg.Any<CancellationToken>())
            .Returns(_ => ++l2IntCalls == 1 ? Result<int>.Success(0) : Result<int>.Success(77));
        mL2.ExistsAsync("l2_reread_val", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        (await hm.GetAsync<int>("l2_reread_val")).Value.Should().Be(77);

        var l2FailCalls = 0;
        mL1.GetAsync<int>("l2_reread_fail", Arg.Any<CancellationToken>()).Returns(Result<int>.Success(0));
        mL1.ExistsAsync("l2_reread_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        mL2.GetAsync<int>("l2_reread_fail", Arg.Any<CancellationToken>())
            .Returns(_ => ++l2FailCalls == 1 ? Result<int>.Success(0) : Result<int>.Failure(new Error("L2.Err", "Err")));
        mL2.ExistsAsync("l2_reread_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(true));
        (await hm.GetAsync<int>("l2_reread_fail")).Value.Should().Be(0);

        // Verify all 4 TryReadL2Async fault branches mark L2ProbeStatus.Faulted so GetOrCreateAsync skips L2.GetOrCreateAsync and L2.SetAsync
        mL1.GetOrCreateAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<Func<CancellationToken, Task<string>>>(1)(ci.ArgAt<CancellationToken>(3)).ContinueWith(t => Result<string>.Success(t.Result)));

        foreach (var faultCase in new[] { "f_get_throw", "f_get_fail", "f_ex_throw", "f_ex_fail" })
        {
            mL1.GetAsync<string>(faultCase, Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
            mL1.ExistsAsync(faultCase, Arg.Any<CancellationToken>()).Returns(Result<bool>.Success(false));
        }

        mL2.GetAsync<string>("f_get_throw", Arg.Any<CancellationToken>()).Returns<Task<Result<string?>>>(_ => throw new TimeoutException("g"));
        mL2.GetAsync<string>("f_get_fail", Arg.Any<CancellationToken>()).Returns(Result<string?>.Failure(new Error("L2.G", "g")));
        mL2.GetAsync<string>("f_ex_throw", Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        mL2.ExistsAsync("f_ex_throw", Arg.Any<CancellationToken>()).Returns<Task<Result<bool>>>(_ => throw new TimeoutException("e"));
        mL2.GetAsync<string>("f_ex_fail", Arg.Any<CancellationToken>()).Returns(Result<string?>.Success(null));
        mL2.ExistsAsync("f_ex_fail", Arg.Any<CancellationToken>()).Returns(Result<bool>.Failure(new Error("L2.E", "e")));

        foreach (var faultCase in new[] { "f_get_throw", "f_get_fail", "f_ex_throw", "f_ex_fail" })
        {
            (await hm.GetOrCreateAsync(faultCase, _ => Task.FromResult("origin_ok"))).Value.Should().Be("origin_ok");
            await mL2.DidNotReceive().GetOrCreateAsync(faultCase, Arg.Any<Func<CancellationToken, Task<string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>());
            await mL2.DidNotReceive().SetAsync(faultCase, Arg.Any<string>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>());
        }
    }

    private sealed class StrictEmptyRejectingDimProvider : ICacheProvider
    {
        private readonly Dictionary<string, object?> _store = new(StringComparer.Ordinal);

        public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("Empty key must be skipped by DIM");
            if (_store.TryGetValue(key, out var v) && v is T tv) return Task.FromResult(Result<T?>.Success(tv));
            return Task.FromResult(Result<T?>.Success(default));
        }

        public Task<Result<T>> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, CacheEntryOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<bool>> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (key == "reject_me") return Task.FromResult(Result<bool>.Success(false));
            _store[key] = value;
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("Empty key must be skipped by DIM");
            return Task.FromResult(Result<bool>.Success(_store.Remove(key)));
        }

        public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));

        public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(_store.ContainsKey(key)));
    }

    private sealed class FailingMinimalProvider : ICacheProvider
    {
        public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<T?>.Failure(new Error("Test.Fail", "Fail")));

        public Task<Result<T>> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, CacheEntryOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<T>.Failure(new Error("Test.Fail", "Fail")));

        public Task<Result<bool>> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.Fail", "Fail")));

        public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.Fail", "Fail")));

        public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.Fail", "Fail")));

        public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.Fail", "Fail")));
    }

    private sealed class FailingMinimalInvalidator : ICacheInvalidator
    {
        public Task<Result<bool>> InvalidateAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.InvFail", "Fail")));

        public Task<Result<bool>> InvalidateByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.InvFail", "Fail")));

        public Task<Result<bool>> InvalidateByPrefixesAsync(IEnumerable<string> prefixes, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.InvFail", "Fail")));

        public Task<Result<bool>> InvalidateByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.InvFail", "Fail")));

        public Task<Result<bool>> InvalidateByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Failure(new Error("Test.InvFail", "Fail")));
    }
}

public sealed record ForensicSampleDto(int Id, string Label);

[JsonSerializable(typeof(ForensicSampleDto))]
internal sealed partial class ForensicJsonContext : JsonSerializerContext;
