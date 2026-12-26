// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Result;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Caching.Tests;

public sealed class CoreBoundaryAndDiagnosticsMutationTests
{
    [Fact]
    public void StartActivity_WhenListenerActive_PopulatesOperationProviderAndKeyRedactionTags()
    {
        var captured = new AsyncLocal<List<Activity>> { Value = [] };
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => captured.Value?.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);

        using var redacted = CacheDiagnostics.StartActivity("get", "memory", "pii-secret-key", includeSensitiveKey: false);
        redacted.Should().NotBeNull();
        redacted!.GetTagItem("cache.operation").Should().Be("get");
        redacted.GetTagItem("cache.provider").Should().Be("memory");
        redacted.GetTagItem("cache.key").Should().Be("[redacted]");

        using var raw = CacheDiagnostics.StartActivity("set", "hybrid", "visible-key", includeSensitiveKey: true);
        raw.Should().NotBeNull();
        raw!.GetTagItem("cache.operation").Should().Be("set");
        raw.GetTagItem("cache.provider").Should().Be("hybrid");
        raw.GetTagItem("cache.key").Should().Be("visible-key");
    }

    [Fact]
    public async Task AddTenantPartitionedCache_BeforeAddHybridCacheAndAddMicrosoftHybridCache_PreservesTenantDecorator()
    {
        var currentTenant = "tenant-alpha";

        var hybridServices = new ServiceCollection();
        hybridServices.AddSingleton<ICacheProvider>(_ => new MemoryCacheProvider());
        hybridServices.AddTenantPartitionedCache(_ => currentTenant);
        hybridServices.AddHybridCache(_ => new MemoryCacheProvider(), _ => new MemoryCacheProvider());

        await using (var sp = hybridServices.BuildServiceProvider())
        {
            var cache = sp.GetRequiredService<ICacheProvider>();
            var tagged = sp.GetRequiredService<ITaggedCacheProvider>();
            cache.Should().BeOfType<TenantPartitionedCacheProvider>();
            tagged.Should().BeSameAs(cache);

            (await cache.SetAsync("shared-key", "alpha-val")).Value.Should().BeTrue();
            currentTenant = "tenant-beta";
            (await cache.GetAsync<string>("shared-key")).Value.Should().BeNull();
        }

        currentTenant = "tenant-ms-1";
        var msServices = new ServiceCollection();
        msServices.AddTenantPartitionedCache(_ => currentTenant);
        msServices.AddMicrosoftHybridCache();

        await using (var msSp = msServices.BuildServiceProvider())
        {
            var cache = msSp.GetRequiredService<ICacheProvider>();
            cache.Should().BeOfType<TenantPartitionedCacheProvider>();

            (await cache.SetAsync("ms-key", "ms-1")).Value.Should().BeTrue();
            currentTenant = "tenant-ms-2";
            (await cache.GetAsync<string>("ms-key")).Value.Should().BeNull();
        }
    }

    [Fact]
    public async Task TenantPartitionedCacheProvider_SetManyAsyncWithNullItemKey_ThrowsArgumentNullException()
    {
        using var inner = new MemoryCacheProvider();
        var provider = new TenantPartitionedCacheProvider(inner, () => "tenant-1");

        var items = new[]
        {
            new KeyValuePair<string, string>("valid", "ok"),
            new KeyValuePair<string, string>(null!, "bad")
        };

        var act = () => provider.SetManyAsync(items);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task HybridCacheProvider_DegradedFallbacksAndGetManyMerge_EmitExactErrorDiagnosticsAndValues()
    {
        var recordedErrors = new ConcurrentBag<(string? Provider, string? Code)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == CacheDiagnostics.MeterName && instrument.Name == "cache.errors")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? prov = null;
            string? code = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "cache.provider") prov = tag.Value as string;
                if (tag.Key == "error.code") code = tag.Value as string;
            }
            recordedErrors.Add((prov, code));
        });
        meterListener.Start();

        using var l1 = new MemoryCacheProvider();
        var l2 = Substitute.For<ICacheProvider>();

        // 1. GetManyAsync merges L1 hits with L2 hits
        await l1.SetAsync("k-l1", "from-l1");
        l2.GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyDictionary<string, string>>.Success(
                new Dictionary<string, string> { ["k-l2"] = "from-l2" }));

        var hybrid = new HybridCacheProvider(l1, l2);
        var many = await hybrid.GetManyAsync<string>(["k-l1", "k-l2"]);
        many.IsSuccess.Should().BeTrue();
        many.Value.Should().ContainKey("k-l1").WhoseValue.Should().Be("from-l1");
        many.Value.Should().ContainKey("k-l2").WhoseValue.Should().Be("from-l2");

        // 2. GetAsync<int> when L2 returns default(int) (0) and ExistsAsync throws -> records L2_EXISTS_FAILED
        l2.GetAsync<int>("zero-exists-throw", Arg.Any<CancellationToken>())
            .Returns(Result<int>.Success(0));
        l2.ExistsAsync("zero-exists-throw", Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("l2 exists boom"));

        var zeroThrowRes = await hybrid.GetAsync<int>("zero-exists-throw");
        zeroThrowRes.IsSuccess.Should().BeTrue();
        recordedErrors.Should().Contain(e => e.Provider == "hybrid" && e.Code == "L2_EXISTS_FAILED");

        // 3. GetAsync<string> when L2 initial read returns null, ExistsAsync returns true, and L2 reread fails or throws
        var rereadCall = 0;
        l2.GetAsync<string?>("reread-fail", Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref rereadCall) == 1
                ? Result<string?>.Success(null)
                : Result<string?>.Failure(new Error("L2.Fail", "reread fail")));
        l2.ExistsAsync("reread-fail", Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(true));

        var rereadFailRes = await hybrid.GetAsync<string>("reread-fail");
        rereadFailRes.IsSuccess.Should().BeTrue();
        rereadFailRes.Value.Should().BeNull();

        var rereadThrowCall = 0;
        l2.GetAsync<int>("reread-throw", Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref rereadThrowCall) == 1
                ? Task.FromResult(Result<int>.Success(0))
                : Task.FromException<Result<int>>(new InvalidOperationException("reread throw")));
        l2.ExistsAsync("reread-throw", Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(true));

        var rereadThrowRes = await hybrid.GetAsync<int>("reread-throw");
        rereadThrowRes.IsSuccess.Should().BeTrue();
        rereadThrowRes.Value.Should().Be(0);
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_PreCanceledTokensAndTelemetry_EnforceContracts()
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddDistributedMemoryCache();
        services.AddMicrosoftHybridCache();

        await using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<MicrosoftHybridCacheProvider>();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await ((Func<Task>)(() => provider.GetAsync<string>("k", cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.GetOrCreateAsync("k", _ => Task.FromResult("v"), cancellationToken: cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.SetAsync("k", "v", cancellationToken: cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.SetWithTagsAsync("k", "v", ["t1"], cancellationToken: cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.RemoveAsync("k", cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.RemoveManyAsync(["k1"], cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.RemoveByPrefixAsync("p:", cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.ExistsAsync("k", cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.RemoveByTagAsync("t1", cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => provider.RemoveByTagsAsync(["t1"], cts.Token))).Should().ThrowAsync<OperationCanceledException>();

        var activities = new AsyncLocal<List<Activity>> { Value = [] };
        using var actListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a => activities.Value?.Add(a)
        };
        ActivitySource.AddActivityListener(actListener);

        var hits = new ConcurrentBag<(string? Provider, string? Op)>();
        var evictions = new ConcurrentBag<(string? Provider, string? Reason, long Value)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == CacheDiagnostics.MeterName && (inst.Name == "cache.hits" || inst.Name == "cache.evictions"))
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            string? prov = null;
            string? op = null;
            string? reason = null;
            foreach (var t in tags)
            {
                if (t.Key == "cache.provider") prov = t.Value as string;
                if (t.Key == "cache.operation") op = t.Value as string;
                if (t.Key == "eviction.reason") reason = t.Value as string;
            }
            if (inst.Name == "cache.hits") hits.Add((prov, op));
            if (inst.Name == "cache.evictions") evictions.Add((prov, reason, val));
        });
        meterListener.Start();

        // Hit when stored value is default(int) == 0 via L1/L2 backing probe
        (await provider.SetAsync("zero-int-ms", 0)).Value.Should().BeTrue();
        var getZero = await provider.GetAsync<int>("zero-int-ms");
        getZero.IsSuccess.Should().BeTrue();
        getZero.Value.Should().Be(0);
        hits.Should().Contain(h => h.Provider == "microsoft-hybrid" && h.Op == nameof(MicrosoftHybridCacheProvider.GetAsync));

        (await provider.RemoveManyAsync(["zero-int-ms"])).Value.Should().Be(1);
        (await provider.RemoveByTagAsync("tag-single")).Value.Should().BeTrue();
        (await provider.RemoveByTagsAsync(["tag-a", "tag-b"])).Value.Should().BeTrue();

        evictions.Should().Contain(e => e.Provider == "microsoft-hybrid" && e.Reason == "explicit_bulk" && e.Value == 1);
        evictions.Should().Contain(e => e.Provider == "microsoft-hybrid" && e.Reason == "tag" && e.Value == 1);
        evictions.Should().Contain(e => e.Provider == "microsoft-hybrid" && e.Reason == "tag" && e.Value == 2);
        activities.Value!.Select(a => a.GetTagItem("cache.operation") as string)
            .Should().Contain(["remove_many", "remove_by_tag", "remove_by_tags"]);
    }

    [Fact]
    public async Task MemoryCacheProvider_DisposedGuardsAndEvictionHitStampedeMetrics_EmitExpectedDiagnostics()
    {
        var hits = new ConcurrentBag<(string? Provider, string? Op)>();
        var evictions = new ConcurrentBag<(string? Provider, string? Reason)>();
        var stampedes = new ConcurrentBag<string?>();

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == CacheDiagnostics.MeterName)
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((inst, _, tags, _) =>
        {
            string? prov = null;
            string? op = null;
            string? reason = null;
            foreach (var t in tags)
            {
                if (t.Key == "cache.provider") prov = t.Value as string;
                if (t.Key == "cache.operation") op = t.Value as string;
                if (t.Key == "eviction.reason") reason = t.Value as string;
            }
            if (inst.Name == "cache.hits") hits.Add((prov, op));
            if (inst.Name == "cache.evictions") evictions.Add((prov, reason));
            if (inst.Name == "cache.stampedes_prevented") stampedes.Add(prov);
        });
        meterListener.Start();

        var fakeTime = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T12:00:00Z"));
        var cache = new MemoryCacheProvider(fakeTime);

        await cache.SetAsync("exp-key", "v", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(5)));
        fakeTime.Advance(TimeSpan.FromSeconds(6));
        (await cache.GetAsync<string>("exp-key")).Value.Should().BeNull();
        evictions.Should().Contain(e => e.Provider == "memory" && e.Reason == "expired");

        await cache.SetAsync("hit-goc", "cached");
        (await cache.GetOrCreateAsync("hit-goc", _ => Task.FromResult("new"))).Value.Should().Be("cached");
        hits.Should().Contain(h => h.Provider == "memory" && h.Op == nameof(MemoryCacheProvider.GetOrCreateAsync));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1 = cache.GetOrCreateAsync("stampede-k", async _ =>
        {
            entered.TrySetResult();
            await gate.Task;
            return "leader";
        });
        await entered.Task;
        var t2 = cache.GetOrCreateAsync("stampede-k", _ => Task.FromResult("follower"));
        await Task.Delay(25);
        gate.TrySetResult();
        (await t1).Value.Should().Be("leader");
        (await t2).Value.Should().Be("leader");
        stampedes.Should().Contain("memory");

        using var canceledCts = new CancellationTokenSource();
        await canceledCts.CancelAsync();
        await ((Func<Task>)(() => cache.SetWithTagsAsync("k", "v", ["t"], cancellationToken: canceledCts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();

        cache.Dispose();
        await ((Func<Task>)(() => cache.GetOrCreateAsync("k", _ => Task.FromResult("v")))).Should().ThrowAsync<ObjectDisposedException>();
        await ((Func<Task>)(() => cache.SetWithTagsAsync("k", "v", ["t"]))).Should().ThrowAsync<ObjectDisposedException>();
        await ((Func<Task>)(() => cache.RemoveAsync("k"))).Should().ThrowAsync<ObjectDisposedException>();
    }
}
