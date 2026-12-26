// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Result;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace EricksonLopez.Caching.Tests;

public sealed partial class MicrosoftHybridCacheProviderTests
{
    public sealed record HybridSampleDto(int Id, string Name);

    [JsonSerializable(typeof(HybridSampleDto))]
    [JsonSerializable(typeof(string))]
    private sealed partial class HybridSampleJsonContext : JsonSerializerContext
    {
    }

    private sealed record UnregisteredDto(string Value);

    private sealed class HybridHarness(
        ServiceProvider provider,
        MicrosoftHybridCacheProvider cache,
        FakeTimeProvider timeProvider) : IDisposable
    {
        public ServiceProvider Provider { get; } = provider;
        public MicrosoftHybridCacheProvider Cache { get; } = cache;
        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public void Dispose() => Provider.Dispose();
    }

    private sealed class FailingHybridCache : HybridCache
    {
        public override ValueTask<T> GetOrCreateAsync<TState, T>(
            string key,
            TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<T>(new InvalidOperationException("l2 down"));

        public override ValueTask SetAsync<T>(
            string key,
            T value,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("l2 set down"));

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("l2 remove down"));

        public override ValueTask RemoveAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("l2 bulk remove down"));

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("l2 tag down"));

        public override ValueTask RemoveByTagAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("l2 tags down"));
    }

    private static HybridHarness CreateHybridHarness(
        IDistributedCache? distributedCache = null,
        JsonSerializerContext? jsonContext = null)
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(fakeTime);
        if (distributedCache is not null)
        {
            services.AddSingleton(distributedCache);
        }

        services.AddMicrosoftHybridCache(jsonSerializerContext: jsonContext ?? HybridSampleJsonContext.Default);
        var sp = services.BuildServiceProvider();
        return new HybridHarness(sp, sp.GetRequiredService<MicrosoftHybridCacheProvider>(), fakeTime);
    }

    [Fact]
    public void Constructor_WhenHybridCacheIsNull_ThrowsArgumentNullException()
    {
        var act = () => new MicrosoftHybridCacheProvider(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void SystemTextJsonHybridCacheSerializerFactory_WhenContextIsNull_ThrowsArgumentNullException()
    {
        var act = () => new SystemTextJsonHybridCacheSerializerFactory(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void JsonTypeInfoHybridCacheSerializer_WhenTypeInfoIsNull_ThrowsArgumentNullException()
    {
        var act = () => new JsonTypeInfoHybridCacheSerializer<HybridSampleDto>(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void SystemTextJsonHybridCacheSerializerFactory_WhenTypeRegisteredAndUnregistered_ReturnsExpectedSerializer()
    {
        var factory = new SystemTextJsonHybridCacheSerializerFactory(HybridSampleJsonContext.Default);

        factory.TryCreateSerializer<HybridSampleDto>(out var registered).Should().BeTrue();
        registered.Should().NotBeNull();

        factory.TryCreateSerializer<UnregisteredDto>(out var unregistered).Should().BeFalse();
        unregistered.Should().BeNull();
    }

    [Fact]
    public async Task GetOrCreateAsync_WhenConcurrentColdMisses_ExecutesFactoryExactlyOnce()
    {
        using var harness = CreateHybridHarness();
        var cache = harness.Cache;
        var factoryCalls = 0;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = new Task<EricksonLopez.Result.Result<HybridSampleDto>>[32];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                await barrier.Task;
                return await cache.GetOrCreateAsync(
                    "stampede:key",
                    async ct =>
                    {
                        Interlocked.Increment(ref factoryCalls);
                        await Task.Delay(15, ct);
                        return new HybridSampleDto(42, "single-flight");
                    },
                    HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)));
            });
        }

        barrier.SetResult();
        var results = await Task.WhenAll(tasks);

        factoryCalls.Should().Be(1);
        results.Should().OnlyContain(r => r.IsSuccess && r.Value.Id == 42 && r.Value.Name == "single-flight");
    }

    [Fact]
    public async Task GetAsync_WhenKeyAbsentAndPresent_DoesNotInvokeFactoryAndReturnsExpectedResult()
    {
        using var harness = CreateHybridHarness();
        var cache = harness.Cache;

        var miss = await cache.GetAsync<HybridSampleDto>("missing:item");
        miss.IsSuccess.Should().BeTrue();
        miss.Value.Should().BeNull();
        (await cache.ExistsAsync("missing:item")).Value.Should().BeFalse();

        var setResult = await cache.SetAsync(
            "present:item",
            new HybridSampleDto(7, "cached"),
            CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        setResult.IsSuccess.Should().BeTrue();
        setResult.Value.Should().BeTrue();

        var hit = await cache.GetAsync<HybridSampleDto>("present:item");
        hit.IsSuccess.Should().BeTrue();
        hit.Value.Should().Be(new HybridSampleDto(7, "cached"));
        (await cache.ExistsAsync("present:item")).Value.Should().BeTrue();
    }

    [Fact]
    public async Task GetAsync_WhenCachedValueIsNull_ReturnsHitWithNull()
    {
        using var harness = CreateHybridHarness();
        var cache = harness.Cache;

        await cache.SetAsync<HybridSampleDto?>("null:item", null, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(2)));
        var res = await cache.GetAsync<HybridSampleDto?>("null:item");

        res.IsSuccess.Should().BeTrue();
        res.Value.Should().BeNull();
    }

    [Fact]
    public async Task SetWithTagsAsync_WhenTagRemoved_EvictsAllTaggedEntries()
    {
        using var harness = CreateHybridHarness();
        var cache = harness.Cache;

        await cache.SetWithTagsAsync("order:1:summary", new HybridSampleDto(1, "summary"), ["order:1", "tenant:alpha"]);
        await cache.SetWithTagsAsync("order:1:lines", new HybridSampleDto(2, "lines"), ["order:1"]);
        await cache.SetWithTagsAsync("order:2:summary", new HybridSampleDto(3, "other"), ["order:2"]);

        var removeTag = await cache.RemoveByTagAsync("order:1");
        removeTag.IsSuccess.Should().BeTrue();

        (await cache.GetAsync<HybridSampleDto>("order:1:summary")).Value.Should().BeNull();
        (await cache.GetAsync<HybridSampleDto>("order:1:lines")).Value.Should().BeNull();
        (await cache.GetAsync<HybridSampleDto>("order:2:summary")).Value.Should().Be(new HybridSampleDto(3, "other"));

        var removeMulti = await cache.RemoveByTagsAsync(["order:2", "   "]);
        removeMulti.IsSuccess.Should().BeTrue();
        (await cache.GetAsync<HybridSampleDto>("order:2:summary")).Value.Should().BeNull();
    }

    [Fact]
    public async Task RemoveAsync_AndRemoveManyAsync_EvictEntriesCorrectly()
    {
        using var harness = CreateHybridHarness();
        var cache = harness.Cache;

        await cache.SetAsync("k1", new HybridSampleDto(1, "one"));
        await cache.SetAsync("k2", new HybridSampleDto(2, "two"));
        await cache.SetAsync("k3", new HybridSampleDto(3, "three"));

        var singleRemove = await cache.RemoveAsync("k1");
        singleRemove.IsSuccess.Should().BeTrue();
        (await cache.GetAsync<HybridSampleDto>("k1")).Value.Should().BeNull();

        var bulkRemove = await cache.RemoveManyAsync(["k2", "k3", ""]);
        bulkRemove.IsSuccess.Should().BeTrue();
        bulkRemove.Value.Should().Be(2);
        (await cache.GetAsync<HybridSampleDto>("k2")).Value.Should().BeNull();
        (await cache.GetAsync<HybridSampleDto>("k3")).Value.Should().BeNull();

        var emptyRemove = await cache.RemoveManyAsync([""]);
        emptyRemove.IsSuccess.Should().BeTrue();
        emptyRemove.Value.Should().Be(0);
    }

    [Fact]
    public async Task TenantPartitionedCacheProvider_WithMicrosoftHybridCache_IsolatesAndClearsTenants()
    {
        using var harness = CreateHybridHarness();
        var activeTenant = "tenant-a";
        var partitioned = new TenantPartitionedCacheProvider(harness.Cache, () => activeTenant);

        await partitioned.SetWithTagsAsync("profile", new HybridSampleDto(10, "Alpha"), ["users"]);
        await partitioned.SetAsync("orders:1", new HybridSampleDto(11, "AlphaOrder"));

        activeTenant = "tenant-b";
        await partitioned.SetWithTagsAsync("profile", new HybridSampleDto(20, "Beta"), ["users"]);

        // Colon-injection attempt in tenant ID must encode to tenant%3Aadmin and not collide
        activeTenant = "t1:admin";
        await partitioned.SetAsync("profile", new HybridSampleDto(30, "ColonTenant"));

        activeTenant = "tenant-a";
        (await partitioned.GetAsync<HybridSampleDto>("profile")).Value!.Name.Should().Be("Alpha");

        // Sub-prefix removal only evicts orders:1 for tenant-a
        await partitioned.RemoveByPrefixAsync("orders:");
        (await partitioned.GetAsync<HybridSampleDto>("orders:1")).Value.Should().BeNull();
        (await partitioned.GetAsync<HybridSampleDto>("profile")).Value!.Name.Should().Be("Alpha");

        // Tenant-wide clear evicts tenant-a without touching tenant-b or t1:admin
        var cleared = await partitioned.ClearCurrentTenantAsync();
        cleared.IsSuccess.Should().BeTrue();
        (await partitioned.GetAsync<HybridSampleDto>("profile")).Value.Should().BeNull();

        activeTenant = "tenant-b";
        (await partitioned.GetAsync<HybridSampleDto>("profile")).Value!.Name.Should().Be("Beta");

        activeTenant = "t1:admin";
        (await partitioned.GetAsync<HybridSampleDto>("profile")).Value!.Name.Should().Be("ColonTenant");
    }

    [Fact]
    public async Task GetOrCreateAsync_WhenFactoryThrowsOrCancels_HandlesErrorsAndCancellationCorrectly()
    {
        using var harness = CreateHybridHarness();
        var cache = harness.Cache;

        var failure = await cache.GetOrCreateAsync<HybridSampleDto>(
            "fault:key",
            _ => throw new InvalidOperationException("boom"));

        failure.IsFailure.Should().BeTrue();
        failure.Error.Code.Should().Be("Cache.Hybrid.FactoryFailed");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var canceledAct = async () => await cache.GetOrCreateAsync(
            "canceled:key",
            ct => Task.FromResult(new HybridSampleDto(1, "x")),
            cancellationToken: cts.Token);

        await canceledAct.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task AddMicrosoftHybridCache_WithTenantPartitionBeforeAndAfter_ComposesCorrectly()
    {
        var currentTenant = "acme";
        var services = new ServiceCollection();
        services.AddTenantPartitionedCache(_ => currentTenant);
        services.AddMicrosoftHybridCache(
            options => options.MaximumPayloadBytes = 1024 * 512,
            HybridSampleJsonContext.Default);

        using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<ICacheProvider>();
        provider.Should().BeOfType<TenantPartitionedCacheProvider>();

        var result = await provider.GetOrCreateAsync(
            "settings",
            _ => Task.FromResult(new HybridSampleDto(99, "AcmeConfig")),
            CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));

        result.IsSuccess.Should().BeTrue();
        result.Value.Name.Should().Be("AcmeConfig");

        // Underlying HybridCache stores entry under tenant:acme:settings
        var rawHybrid = sp.GetRequiredService<MicrosoftHybridCacheProvider>();
        var rawRead = await rawHybrid.GetAsync<HybridSampleDto>("tenant:acme:settings");
        rawRead.IsSuccess.Should().BeTrue();
        rawRead.Value!.Name.Should().Be("AcmeConfig");

        // Verify configure delegate and serializer factory were genuinely wired into DI
        var hybridOpts = sp.GetRequiredService<IOptions<Microsoft.Extensions.Caching.Hybrid.HybridCacheOptions>>().Value;
        hybridOpts.MaximumPayloadBytes.Should().Be(1024 * 512);
        sp.GetServices<IHybridCacheSerializerFactory>()
            .OfType<SystemTextJsonHybridCacheSerializerFactory>()
            .Should().ContainSingle();
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_WhenUnderlyingHybridThrows_ReturnsFailureResults()
    {
        var provider = new MicrosoftHybridCacheProvider(new FailingHybridCache());

        (await provider.GetAsync<HybridSampleDto>("k")).IsFailure.Should().BeTrue();
        (await provider.SetAsync("k", new HybridSampleDto(1, "a"))).IsFailure.Should().BeTrue();
        (await provider.SetWithTagsAsync("k", new HybridSampleDto(1, "a"), ["t"])).IsFailure.Should().BeTrue();
        (await provider.RemoveAsync("k")).IsFailure.Should().BeTrue();
        (await provider.RemoveManyAsync(["k"])).IsFailure.Should().BeTrue();
        (await provider.RemoveByTagAsync("t")).IsFailure.Should().BeTrue();
        (await provider.RemoveByTagsAsync(["t"])).IsFailure.Should().BeTrue();
        (await provider.RemoveByPrefixAsync("tenant:acme:")).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_WhenTrackedKeysExceedLimit_BoundsMemoryAndSupportsExistsFallback()
    {
        using var harness = CreateHybridHarness();
        var hybridOnly = new MicrosoftHybridCacheProvider(
            harness.Provider.GetRequiredService<HybridCache>(),
            harness.TimeProvider);

        await hybridOnly.SetAsync("bounded:0", new HybridSampleDto(0, "v"));
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));

        for (var i = 1; i < 16_400; i++)
        {
            await hybridOnly.SetAsync($"bounded:{i}", new HybridSampleDto(i, "v"));
        }

        (await hybridOnly.ExistsAsync("bounded:16399")).Value.Should().BeTrue();
        (await hybridOnly.ExistsAsync("bounded:0")).Value.Should().BeFalse();

        // RemoveByTagsAsync with only whitespace returns true without calling HybridCache
        (await hybridOnly.RemoveByTagsAsync([" ", ""])).IsSuccess.Should().BeTrue();
    }

    private sealed class RecordingHybridCache : HybridCache
    {
        public string? LastKey { get; private set; }
        public Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? LastOptions { get; private set; }
        public IReadOnlyList<string>? LastTags { get; private set; }
        public int GetCallCount { get; private set; }
        public int RemoveCallCount { get; private set; }
        public int RemoveByTagCallCount { get; private set; }

        public override async ValueTask<T> GetOrCreateAsync<TState, T>(
            string key,
            TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            GetCallCount++;
            LastKey = key;
            LastOptions = options;
            LastTags = tags?.ToArray();
            return await factory(state, cancellationToken);
        }

        public override ValueTask SetAsync<T>(
            string key,
            T value,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            LastKey = key;
            LastOptions = options;
            LastTags = tags?.ToArray();
            return ValueTask.CompletedTask;
        }

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            RemoveCallCount++;
            return ValueTask.CompletedTask;
        }

        public override ValueTask RemoveAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
        {
            RemoveCallCount++;
            return ValueTask.CompletedTask;
        }

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            RemoveByTagCallCount++;
            return ValueTask.CompletedTask;
        }

        public override ValueTask RemoveByTagAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
        {
            RemoveByTagCallCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingDistributedCache : IDistributedCache
    {
        public byte[]? Get(string key) => throw new InvalidOperationException("dist down");
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
            Task.FromException<byte[]?>(new InvalidOperationException("dist down"));
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) { }
        public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) { }
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => Task.CompletedTask;
    }

    private sealed class StaticValueHybridCache(object? value) : HybridCache
    {
        public override ValueTask<T> GetOrCreateAsync<TState, T>(
            string key,
            TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default) =>
            new((T)value!);

        public override ValueTask SetAsync<T>(string key, T v, Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class MinimalCacheProvider : ICacheProvider
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal) { "k1" };

        public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<T?>.Success(default));

        public Task<Result<T>> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            CacheEntryOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<T>.Success(default!));

        public Task<Result<bool>> SetAsync<T>(
            string key,
            T value,
            CacheEntryOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));

        public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(_keys.Remove(key)));

        public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));

        public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            key == "fail-exists"
                ? Task.FromResult(Result<bool>.Failure(new Error("Cache.ExistsError", "probe failed")))
                : Task.FromResult(Result<bool>.Success(_keys.Contains(key)));
    }

    private sealed class SpyMemoryCache : IMemoryCache
    {
        private readonly MemoryCache _inner = new(Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        public int TryGetValueCallCount { get; private set; }

        public ICacheEntry CreateEntry(object key) => _inner.CreateEntry(key);
        public void Dispose() => _inner.Dispose();
        public void Remove(object key) => _inner.Remove(key);
        public bool TryGetValue(object key, out object? value)
        {
            TryGetValueCallCount++;
            return _inner.TryGetValue(key, out value);
        }
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_WhenArgumentsInvalidOrCanceled_ThrowsExpectedExceptions()
    {
        var cache = new MicrosoftHybridCacheProvider(new RecordingHybridCache());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.GetAsync<string>(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.GetAsync<string>("k", cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.GetOrCreateAsync<string>(null!, _ => Task.FromResult("x")));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.GetOrCreateAsync<string>("k", null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.GetOrCreateAsync<string>("k", _ => Task.FromResult("x"), cancellationToken: cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.SetAsync(null!, "v"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.SetAsync("k", "v", cancellationToken: cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.SetWithTagsAsync(null!, "v", ["t"]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.SetWithTagsAsync("k", "v", null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.SetWithTagsAsync("k", "v", ["t"], cancellationToken: cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.RemoveAsync(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.RemoveAsync("k", cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.RemoveManyAsync(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.RemoveManyAsync(["k"], cts.Token));

        await Assert.ThrowsAsync<ArgumentException>(() => cache.RemoveByPrefixAsync(" "));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.RemoveByPrefixAsync("p:", cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.ExistsAsync(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.ExistsAsync("k", cts.Token));

        await Assert.ThrowsAsync<ArgumentException>(() => cache.RemoveByTagAsync(" "));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.RemoveByTagAsync("t", cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.RemoveByTagsAsync(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.RemoveByTagsAsync(["t"], cts.Token));
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_WhenOperationsExecute_EmitsExpectedActivitiesAndTrueResults()
    {
        var recorded = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CacheDiagnostics.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (Equals(a.GetTagItem("cache.provider"), "microsoft-hybrid"))
                {
                    recorded.Add(a);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        using var harness = CreateHybridHarness();
        var cache = harness.Cache;

        (await cache.SetAsync("act:1", new HybridSampleDto(1, "a"))).Value.Should().BeTrue();
        (await cache.SetWithTagsAsync("act:2", new HybridSampleDto(2, "b"), ["t1"])).Value.Should().BeTrue();
        (await cache.GetAsync<HybridSampleDto>("act:1")).Value!.Id.Should().Be(1);
        (await cache.GetOrCreateAsync("act:3", _ => Task.FromResult(new HybridSampleDto(3, "c")))).Value.Id.Should().Be(3);
        (await cache.ExistsAsync("act:3")).Value.Should().BeTrue();
        (await cache.RemoveByPrefixAsync("act:")).Value.Should().BeTrue();
        (await cache.RemoveAsync("act:3")).Value.Should().BeTrue();
        (await cache.RemoveManyAsync(["act:1", "act:2"])).IsSuccess.Should().BeTrue();
        (await cache.RemoveByTagAsync("t1")).Value.Should().BeTrue();
        (await cache.RemoveByTagsAsync(["t1"])).Value.Should().BeTrue();

        var operations = recorded
            .Select(a => a.GetTagItem("cache.operation")?.ToString())
            .Where(op => op is not null)
            .ToList();

        operations.Should().Contain([
            "set",
            "set_with_tags",
            "get",
            "get_or_create",
            "exists",
            "remove_by_prefix",
            "remove",
            "remove_many",
            "remove_by_tag",
            "remove_by_tags"
        ]);
    }

    private sealed class DescendingTimeProvider : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow()
        {
            var current = Interlocked.Add(ref _ticks, -TimeSpan.TicksPerSecond);
            return new DateTimeOffset(current, TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_WithOptionsAndTags_MapsDurationsAndDeduplicatesTags()
    {
        var recorder = new RecordingHybridCache();
        var provider = new MicrosoftHybridCacheProvider(recorder);

        // HybridCacheEntryOptions with explicit Local + Distributed durations overriding Absolute and Sliding
        var hybridAll = new HybridCacheEntryOptions
        {
            LocalCacheDuration = TimeSpan.FromSeconds(15),
            DistributedCacheDuration = TimeSpan.FromMinutes(10),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(3),
            SlidingExpiration = TimeSpan.FromMinutes(1)
        };
        await provider.SetAsync("tenant:acme:item1", "v1", hybridAll);
        recorder.LastOptions!.LocalCacheExpiration.Should().Be(TimeSpan.FromSeconds(15));
        recorder.LastOptions.Expiration.Should().Be(TimeSpan.FromMinutes(10));
        recorder.LastTags.Should().BeEquivalentTo(["__tenant:acme"]);

        // HybridCacheEntryOptions with both Absolute and Sliding (Absolute takes precedence)
        var hybridAbsAndSlide = new HybridCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(45),
            SlidingExpiration = TimeSpan.FromSeconds(12)
        };
        await provider.SetAsync("plain:abs", "v2", hybridAbsAndSlide);
        recorder.LastOptions!.Expiration.Should().Be(TimeSpan.FromSeconds(45));
        recorder.LastOptions.LocalCacheExpiration.Should().Be(TimeSpan.FromSeconds(45));
        recorder.LastTags.Should().BeNull();

        // Malformed tenant key with empty tenant segment must not produce __tenant: tag
        await provider.SetAsync("tenant::bad", "v2b");
        recorder.LastTags.Should().BeNull();

        // HybridCacheEntryOptions with only SlidingExpiration
        var hybridSliding = new HybridCacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(25) };
        await provider.SetAsync("plain:slide", "v3", hybridSliding);
        recorder.LastOptions!.Expiration.Should().Be(TimeSpan.FromSeconds(25));
        recorder.LastOptions.LocalCacheExpiration.Should().Be(TimeSpan.FromSeconds(25));

        // Plain CacheEntryOptions with both Absolute + Sliding, Sliding only, and empty
        var baseBoth = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30),
            SlidingExpiration = TimeSpan.FromSeconds(10)
        };
        await provider.SetAsync("base:abs", "v4", baseBoth);
        recorder.LastOptions!.Expiration.Should().Be(TimeSpan.FromSeconds(30));
        recorder.LastOptions.LocalCacheExpiration.Should().Be(TimeSpan.FromSeconds(30));

        await provider.SetAsync("base:slide", "v5", CacheEntryOptions.FromSliding(TimeSpan.FromSeconds(20)));
        recorder.LastOptions!.Expiration.Should().Be(TimeSpan.FromSeconds(20));
        recorder.LastOptions.LocalCacheExpiration.Should().Be(TimeSpan.FromSeconds(20));

        await provider.SetAsync("base:empty", "v6", new CacheEntryOptions());
        recorder.LastOptions.Should().BeNull();

        // optionsTags-only deduplication and whitespace filtering (no additionalTags)
        var optionsTagsOnly = new CacheEntryOptions { Tags = [" ", null!, "optA", "optA"] };
        await provider.SetAsync("plain:opt-tags", "v6b", optionsTagsOnly);
        recorder.LastTags.Should().BeEquivalentTo(["optA"]);

        // optionsTags on tenant-prefixed key must preserve __tenant tag via ??= (not overwrite tagList)
        await provider.SetAsync("tenant:acme:item2", "v6c", new CacheEntryOptions { Tags = ["optA"] });
        recorder.LastTags.Should().BeEquivalentTo(["__tenant:acme", "optA"]);

        // Tag deduplication, whitespace filtering, and __tenant extraction
        var optsWithTags = new CacheEntryOptions { Tags = [" ", "tagA", "tagA", "__tenant:acme"] };
        await provider.SetWithTagsAsync("tenant:acme:order", "v7", ["tagB", "tagA", "  ", null!], optsWithTags);
        recorder.LastTags.Should().BeEquivalentTo(["__tenant:acme", "tagA", "tagB"]);
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_WithDistributedAndLocalProbes_HandlesExistsAndTenantPrefixEdgeCases()
    {
        var l1 = new MemoryCache(Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var l2 = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var recorder = new RecordingHybridCache();

        // 1. Distributed-only ExistsAsync probe & GetAsync behavior
        var distOnly = new MicrosoftHybridCacheProvider(recorder, localCache: null, distributedCache: l2);
        (await distOnly.ExistsAsync("dist:key")).Value.Should().BeFalse();
        (await distOnly.GetAsync<string>("dist:key")).Value.Should().BeNull();
        await l2.SetAsync("dist:key", [1, 2, 3]);
        (await distOnly.ExistsAsync("dist:key")).Value.Should().BeTrue();
        (await distOnly.GetAsync<string>("dist:key")).Value.Should().BeNull();

        // 2. Local-only ExistsAsync probe
        var localOnly = new MicrosoftHybridCacheProvider(recorder, localCache: l1, distributedCache: null);
        (await localOnly.ExistsAsync("local:key")).Value.Should().BeFalse();
        (await localOnly.GetAsync<string>("local:key")).Value.Should().BeNull();
        l1.Set("local:key", "present");
        (await localOnly.ExistsAsync("local:key")).Value.Should().BeTrue();
        (await localOnly.GetAsync<string>("local:key")).Value.Should().BeNull();

        // 2a. Non-default value from HybridCache skips ExistsCoreAsync (even when distributed cache throws)
        var hitWithoutProbe = new MicrosoftHybridCacheProvider(
            new StaticValueHybridCache("cached-hit"),
            localCache: null,
            distributedCache: new ThrowingDistributedCache());
        var hitRes = await hitWithoutProbe.GetAsync<string>("any:hit");
        hitRes.IsSuccess.Should().BeTrue();
        hitRes.Value.Should().Be("cached-hit");

        // When HybridCache returns null, GetAsync invokes ExistsCoreAsync on distributedCache-only provider
        var nullMissProbe = new MicrosoftHybridCacheProvider(
            recorder,
            localCache: null,
            distributedCache: new ThrowingDistributedCache());
        (await nullMissProbe.GetAsync<string>("any:miss")).IsFailure.Should().BeTrue();

        // 2b. TrackKey is populated by GetOrCreateAsync and SetWithTagsAsync, and removed by RemoveManyAsync
        var trackedOnly = new MicrosoftHybridCacheProvider(recorder);
        await trackedOnly.GetOrCreateAsync("tracked:getorcreate", _ => Task.FromResult("ok"));
        (await trackedOnly.ExistsAsync("tracked:getorcreate")).Value.Should().BeTrue();
        await trackedOnly.SetWithTagsAsync("tracked:settags", "ok", ["tag1"]);
        (await trackedOnly.ExistsAsync("tracked:settags")).Value.Should().BeTrue();
        (await trackedOnly.RemoveManyAsync(["tracked:getorcreate", "tracked:settags"])).Value.Should().Be(2);
        (await trackedOnly.ExistsAsync("tracked:getorcreate")).Value.Should().BeFalse();
        (await trackedOnly.ExistsAsync("tracked:settags")).Value.Should().BeFalse();

        // 2c. Local-only probe actually inspects _localCache when HybridCache returns default
        using var spyL1 = new SpyMemoryCache();
        var localSpyProvider = new MicrosoftHybridCacheProvider(recorder, localCache: spyL1, distributedCache: null);
        await localSpyProvider.GetAsync<string>("spy:missing");
        spyL1.TryGetValueCallCount.Should().BeGreaterThan(0);

        // 2c. Metrics verification for GetAsync hit and miss
        long hitCount = 0;
        long missCount = 0;
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == CacheDiagnostics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            var isMsHybrid = false;
            foreach (var tag in tags)
            {
                if (tag.Key == "cache.provider" && Equals(tag.Value, "microsoft-hybrid"))
                {
                    isMsHybrid = true;
                    break;
                }
            }

            if (!isMsHybrid)
            {
                return;
            }

            if (instrument.Name == "cache.hits")
            {
                Interlocked.Add(ref hitCount, measurement);
            }
            else if (instrument.Name == "cache.misses")
            {
                Interlocked.Add(ref missCount, measurement);
            }
        });
        meterListener.Start();

        using var harness = CreateHybridHarness();
        await harness.Cache.GetAsync<HybridSampleDto>("metric:miss");
        await harness.Cache.SetAsync("metric:hit", new HybridSampleDto(5, "five"));
        await harness.Cache.GetAsync<HybridSampleDto>("metric:hit");
        hitCount.Should().BeGreaterThanOrEqualTo(1);
        missCount.Should().BeGreaterThanOrEqualTo(1);

        // 3. Throwing distributed cache returns ExistsFailed error with key in description
        var throwingProvider = new MicrosoftHybridCacheProvider(recorder, localCache: null, distributedCache: new ThrowingDistributedCache());
        var errRes = await throwingProvider.ExistsAsync("bad:key");
        errRes.IsFailure.Should().BeTrue();
        errRes.Error.Code.Should().Be("Cache.Hybrid.ExistsFailed");
        errRes.Error.Description.Should().Contain("bad:key");

        // 4. RemoveByPrefixAsync short-circuits when no tracked keys match and skips tag call for malformed tenant prefixes
        await distOnly.RemoveByPrefixAsync("tenant:");
        await distOnly.RemoveByPrefixAsync("tenant:acme");
        await distOnly.RemoveByPrefixAsync("tenant:acme:sub:");
        recorder.RemoveByTagCallCount.Should().Be(0);
        await distOnly.RemoveByPrefixAsync("tenant:acme:");
        recorder.RemoveByTagCallCount.Should().Be(1);

        // 5. RemoveManyAsync / RemoveByTagsAsync with empty or whitespace inputs do not call FailingHybridCache
        var failing = new MicrosoftHybridCacheProvider(new FailingHybridCache());
        (await failing.RemoveManyAsync([])).Value.Should().Be(0);
        (await failing.RemoveByPrefixAsync("nomatch:")).Value.Should().BeTrue();
        (await failing.RemoveByTagsAsync([" ", ""])).Value.Should().BeTrue();

        l1.Dispose();
    }

    [Fact]
    public async Task MicrosoftHybridCacheProvider_WhenTrackedKeysAtExactBoundary_RetainsBeforeLimitAndEvictsOldestAtLimit()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var recorder = new RecordingHybridCache();
        var provider = new MicrosoftHybridCacheProvider(recorder, fakeTime);

        await provider.SetAsync("cap:0", "v0");
        fakeTime.Advance(TimeSpan.FromSeconds(1));

        for (var i = 1; i < 16_384; i++)
        {
            await provider.SetAsync($"cap:{i}", "v");
        }

        // Exactly at 16,384 keys: cap:0 must still be tracked
        (await provider.ExistsAsync("cap:0")).Value.Should().BeTrue();

        // Refresh cap:0 so cap:1 becomes the oldest? No, advance before adding cap:16384 so cap:0 (tick 0) is oldest and evicted!
        fakeTime.Advance(TimeSpan.FromSeconds(1));
        await provider.SetAsync("cap:16384", "v");

        (await provider.ExistsAsync("cap:0")).Value.Should().BeFalse();
        (await provider.ExistsAsync("cap:16384")).Value.Should().BeTrue();

        // Verify custom TimeProvider governs eviction ordering (DescendingTimeProvider assigns oldest ticks to newest inserts)
        var descendingProvider = new MicrosoftHybridCacheProvider(new RecordingHybridCache(), new DescendingTimeProvider());
        for (var i = 0; i < 16_384; i++)
        {
            await descendingProvider.SetAsync($"desc:{i}", "v");
        }

        await descendingProvider.SetAsync("desc:16384", "v");
        (await descendingProvider.ExistsAsync("desc:0")).Value.Should().BeTrue();
        (await descendingProvider.ExistsAsync("desc:16383")).Value.Should().BeFalse();
    }

    [Fact]
    public async Task CachingServiceCollectionExtensions_AndSerializerGuards_BehaveAsContracted()
    {
        IServiceCollection? nullServices = null;
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddMemoryCacheProvider());
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddMicrosoftHybridCache());
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddHybridCache(_ => null!, _ => null!));
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddCacheInvalidator());

        var serializer = new JsonTypeInfoHybridCacheSerializer<HybridSampleDto>(HybridSampleJsonContext.Default.HybridSampleDto);
        var ex = Assert.Throws<ArgumentNullException>(() => serializer.Serialize(new HybridSampleDto(1, "a"), null!));
        ex.ParamName.Should().Be("target");

        // Default AddMicrosoftHybridCache without configure or jsonSerializerContext
        var services = new ServiceCollection();
        services.AddMicrosoftHybridCache();
        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<TimeProvider>().Should().BeSameAs(TimeProvider.System);
        var tagged = sp.GetRequiredService<ITaggedCacheProvider>();
        tagged.Should().BeSameAs(sp.GetRequiredService<MicrosoftHybridCacheProvider>());
        sp.GetRequiredService<ICacheProvider>().Should().BeSameAs(tagged);

        // ICacheProvider.RemoveManyAsync & GetManyAsync default interface methods
        ICacheProvider minimal = new MinimalCacheProvider();
        var removed = await minimal.RemoveManyAsync(["k1", "missing1", "missing2"]);
        removed.IsSuccess.Should().BeTrue();
        removed.Value.Should().Be(1);

        var getManyFailed = await minimal.GetManyAsync<string>(["fail-exists"]);
        getManyFailed.IsFailure.Should().BeTrue();
        getManyFailed.Error.Code.Should().Be("Cache.ExistsError");
    }
}
