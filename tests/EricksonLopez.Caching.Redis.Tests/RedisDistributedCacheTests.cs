// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

public sealed class RedisDistributedCacheTests
{
    private static (RedisDistributedCache Cache, IDatabase Db, Dictionary<string, Dictionary<string, RedisValue>> Store, FakeTimeProvider Time) CreateInMemoryRedisDistributedCache(
        string? instanceName = "app")
    {
        var store = new Dictionary<string, Dictionary<string, RedisValue>>(StringComparer.Ordinal);
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var db = Substitute.For<IDatabase>();
        var mux = Substitute.For<IConnectionMultiplexer>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);

        db.When(d => d.HashSet(Arg.Any<RedisKey>(), Arg.Any<HashEntry[]>(), Arg.Any<CommandFlags>()))
            .Do(ci =>
            {
                var key = ci.Arg<RedisKey>().ToString();
                var entries = ci.Arg<HashEntry[]>();
                if (!store.TryGetValue(key, out var hash))
                {
                    hash = new Dictionary<string, RedisValue>(StringComparer.Ordinal);
                    store[key] = hash;
                }

                foreach (var e in entries)
                {
                    hash[e.Name.ToString()] = e.Value;
                }
            });

        db.HashSetAsync(Arg.Any<RedisKey>(), Arg.Any<HashEntry[]>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                var key = ci.Arg<RedisKey>().ToString();
                var entries = ci.Arg<HashEntry[]>();
                if (!store.TryGetValue(key, out var hash))
                {
                    hash = new Dictionary<string, RedisValue>(StringComparer.Ordinal);
                    store[key] = hash;
                }

                foreach (var e in entries)
                {
                    hash[e.Name.ToString()] = e.Value;
                }

                return Task.CompletedTask;
            });

        db.HashGet(Arg.Any<RedisKey>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                var key = ci.Arg<RedisKey>().ToString();
                var fields = ci.Arg<RedisValue[]>();
                var results = new RedisValue[fields.Length];
                if (store.TryGetValue(key, out var hash))
                {
                    for (var i = 0; i < fields.Length; i++)
                    {
                        results[i] = hash.TryGetValue(fields[i].ToString(), out var val) ? val : RedisValue.Null;
                    }
                }

                return results;
            });

        db.HashGetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                var key = ci.Arg<RedisKey>().ToString();
                var fields = ci.Arg<RedisValue[]>();
                var results = new RedisValue[fields.Length];
                if (store.TryGetValue(key, out var hash))
                {
                    for (var i = 0; i < fields.Length; i++)
                    {
                        results[i] = hash.TryGetValue(fields[i].ToString(), out var val) ? val : RedisValue.Null;
                    }
                }

                return Task.FromResult(results);
            });

        db.KeyDelete(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci => store.Remove(ci.Arg<RedisKey>().ToString()));

        db.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(store.Remove(ci.Arg<RedisKey>().ToString())));

        var options = Options.Create(new RedisCacheOptions { InstanceName = instanceName });
        var cache = new RedisDistributedCache(mux, options, fakeTime);
        return (cache, db, store, fakeTime);
    }

    [Fact]
    public void Constructor_WhenArgumentsNull_ThrowsArgumentNullException()
    {
        var mux = Substitute.For<IConnectionMultiplexer>();
        var opts = Options.Create(new RedisCacheOptions());

        var act1 = () => new RedisDistributedCache(null!, opts);
        var act2 = () => new RedisDistributedCache(mux, null!);

        act1.Should().Throw<ArgumentNullException>();
        act2.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task SetAndGet_WithSyncAndAsyncOverloads_RoundTripsPayloadAndPrefixesInstance()
    {
        var (cache, db, store, _) = CreateInMemoryRedisDistributedCache("svc:");
        var payload = Encoding.UTF8.GetBytes("hello-hybrid");

        cache.Set("sync-key", payload, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
        store.ContainsKey("svc:sync-key").Should().BeTrue();
        Encoding.UTF8.GetString(cache.Get("sync-key")!).Should().Be("hello-hybrid");

        var bufferWriter = new ArrayBufferWriter<byte>();
        cache.TryGet("sync-key", bufferWriter).Should().BeTrue();
        Encoding.UTF8.GetString(bufferWriter.WrittenSpan).Should().Be("hello-hybrid");

        var seq = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("async-seq"));
        await ((IBufferDistributedCache)cache).SetAsync("async-key", seq, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(3) });

        var asyncBuf = new ArrayBufferWriter<byte>();
        (await cache.TryGetAsync("async-key", asyncBuf)).Should().BeTrue();
        Encoding.UTF8.GetString(asyncBuf.WrittenSpan).Should().Be("async-seq");

        var missingBuf = new ArrayBufferWriter<byte>();
        cache.TryGet("missing", missingBuf).Should().BeFalse();
        (await cache.TryGetAsync("missing", missingBuf)).Should().BeFalse();

        ((IBufferDistributedCache)cache).Set("seq-sync", seq, new DistributedCacheEntryOptions());
        Encoding.UTF8.GetString((await cache.GetAsync("seq-sync"))!).Should().Be("async-seq");

        await cache.SetAsync("bytes-async", payload, new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.MaxValue });
        Encoding.UTF8.GetString((await cache.GetAsync("bytes-async"))!).Should().Be("hello-hybrid");

        cache.Remove("sync-key");
        cache.Get("sync-key").Should().BeNull();

        await cache.RemoveAsync("async-key");
        (await cache.GetAsync("async-key")).Should().BeNull();

        db.Received().KeyExpire(Arg.Any<RedisKey>(), Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task RefreshAndSlidingExpiration_WhenAccessedAndExpired_UpdatesTtlAndEvictsAfterDeadline()
    {
        var (cache, db, _, time) = CreateInMemoryRedisDistributedCache(null);
        var payload = Encoding.UTF8.GetBytes("sliding-data");

        await cache.SetAsync(
            "sld",
            payload,
            new DistributedCacheEntryOptions
            {
                SlidingExpiration = TimeSpan.FromMinutes(2),
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5)
            });
        await db.Received().KeyExpireAsync((RedisKey)"sld", TimeSpan.FromMinutes(2), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        db.ClearReceivedCalls();
        cache.Refresh("sld");
        db.Received().HashGet((RedisKey)"sld", Arg.Is<RedisValue[]>(f => f.Length == 2), Arg.Any<CommandFlags>());
        db.Received().KeyExpire((RedisKey)"sld", TimeSpan.FromMinutes(2), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        db.ClearReceivedCalls();
        await cache.RefreshAsync("sld");
        await db.Received().HashGetAsync((RedisKey)"sld", Arg.Is<RedisValue[]>(f => f.Length == 2), Arg.Any<CommandFlags>());

        time.Advance(TimeSpan.FromMinutes(6));
        (await cache.GetAsync("sld")).Should().BeNull();
        cache.Get("sld").Should().BeNull();

        // Sliding-only without absolute cap (assert KeyExpireAsync immediately after SetAsync before GetAsync)
        db.ClearReceivedCalls();
        await cache.SetAsync("sld-only", payload, new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(45) });
        await db.Received().KeyExpireAsync((RedisKey)"sld-only", TimeSpan.FromSeconds(45), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());
        (await cache.GetAsync("sld-only")).Should().NotBeNull();
    }

    [Fact]
    public void AddRedisDistributedCache_AllOverloads_RegisterIDistributedCacheWithoutOverwritingICacheProvider()
    {
        var mux = Substitute.For<IConnectionMultiplexer>();

        var s1 = new ServiceCollection();
        s1.AddMemoryCacheProvider();
        s1.AddRedisDistributedCache(opts => opts.InstanceName = "node1");
        using (var sp1 = s1.BuildServiceProvider())
        {
            sp1.GetRequiredService<IDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp1.GetRequiredService<IBufferDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp1.GetRequiredService<ICacheProvider>().Should().BeOfType<MemoryCacheProvider>();
        }

        var s2 = new ServiceCollection();
        s2.AddRedisDistributedCache(mux, opts => opts.Database = 2);
        using (var sp2 = s2.BuildServiceProvider())
        {
            sp2.GetRequiredService<IDistributedCache>().Should().BeOfType<RedisDistributedCache>();
        }

        var s3 = new ServiceCollection();
        s3.AddRedisDistributedCache(_ => mux);
        using (var sp3 = s3.BuildServiceProvider())
        {
            sp3.GetRequiredService<IDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp3.GetRequiredService<TimeProvider>().Should().BeSameAs(TimeProvider.System);
        }

        // Also verify AddRedisCaching registers IDistributedCache / IBufferDistributedCache
        var s4 = new ServiceCollection();
        s4.AddRedisCaching(mux);
        using (var sp4 = s4.BuildServiceProvider())
        {
            sp4.GetRequiredService<IDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp4.GetRequiredService<IBufferDistributedCache>().Should().BeOfType<RedisDistributedCache>();
        }

        // Null-argument guards on all AddRedisDistributedCache overloads
        IServiceCollection? nullServices = null;
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddRedisDistributedCache(_ => { }));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddRedisDistributedCache((Action<RedisCacheOptions>)null!));
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddRedisDistributedCache(mux));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddRedisDistributedCache((IConnectionMultiplexer)null!));
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddRedisDistributedCache(_ => mux));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddRedisDistributedCache((Func<IServiceProvider, IConnectionMultiplexer>)null!));
    }

    [Fact]
    public async Task RedisDistributedCache_WhenArgumentsNullOrCanceled_ThrowsExpectedExceptions()
    {
        var (cache, _, _, _) = CreateInMemoryRedisDistributedCache("grd:");
        IBufferDistributedCache bufCache = cache;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var writer = new ArrayBufferWriter<byte>();
        var opts = new DistributedCacheEntryOptions();
        var bytes = new byte[] { 1, 2 };
        var seq = new ReadOnlySequence<byte>(bytes);

        Assert.Throws<ArgumentNullException>(() => cache.Get(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.GetAsync(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.GetAsync("k", cts.Token));

        Assert.Throws<ArgumentNullException>(() => bufCache.TryGet(null!, writer));
        Assert.Throws<ArgumentNullException>(() => bufCache.TryGet("k", null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await bufCache.TryGetAsync(null!, writer));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await bufCache.TryGetAsync("k", null!));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await bufCache.TryGetAsync("k", writer, cts.Token));

        Assert.Throws<ArgumentNullException>(() => cache.Set(null!, bytes, opts));
        Assert.Throws<ArgumentNullException>(() => cache.Set("k", null!, opts));
        Assert.Throws<ArgumentNullException>(() => cache.Set("k", bytes, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.SetAsync(null!, bytes, opts));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.SetAsync("k", null!, opts));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.SetAsync("k", bytes, null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.SetAsync("k", bytes, opts, cts.Token));

        Assert.Throws<ArgumentNullException>(() => bufCache.Set(null!, seq, opts));
        Assert.Throws<ArgumentNullException>(() => bufCache.Set("k", seq, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await bufCache.SetAsync(null!, seq, opts));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await bufCache.SetAsync("k", seq, null!));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await bufCache.SetAsync("k", seq, opts, cts.Token));

        Assert.Throws<ArgumentNullException>(() => cache.Refresh(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.RefreshAsync(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.RefreshAsync("k", cts.Token));

        Assert.Throws<ArgumentNullException>(() => cache.Remove(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => cache.RemoveAsync(null!));
        await Assert.ThrowsAsync<OperationCanceledException>(() => cache.RemoveAsync("k", cts.Token));
    }

    [Fact]
    public async Task RedisDistributedCache_ExpirationMetadataAndBoundaryBranches_BehaveAccurately()
    {
        var (cache, db, store, time) = CreateInMemoryRedisDistributedCache(":::");
        var payload = Encoding.UTF8.GetBytes("edge");

        // 1. InstanceName ":::" normalizes to null (no leading colon on key)
        cache.Set("norm", payload, new DistributedCacheEntryOptions());
        store.ContainsKey("norm").Should().BeTrue();
        db.Received().KeyExpire((RedisKey)"norm", TimeSpan.FromMinutes(5), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        // 2. Concrete AbsoluteExpiration sets exact TTL; zero/past TTL clamps to 1ms
        await cache.SetAsync("abs-90", payload, new DistributedCacheEntryOptions { AbsoluteExpiration = time.GetUtcNow().AddSeconds(90) });
        await db.Received().KeyExpireAsync((RedisKey)"abs-90", TimeSpan.FromSeconds(90), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());
        db.ClearReceivedCalls();
        Encoding.UTF8.GetString(cache.Get("abs-90")!).Should().Be("edge");
        db.DidNotReceive().KeyExpire(Arg.Any<RedisKey>(), Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        await cache.SetAsync("abs-past", payload, new DistributedCacheEntryOptions { AbsoluteExpiration = time.GetUtcNow() });
        await db.Received().KeyExpireAsync((RedisKey)"abs-past", TimeSpan.FromMilliseconds(1), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        // 3. Absolute < Sliding uses AbsoluteRemaining both on Set and on Refresh/Get
        cache.Set("abs-lt-sld", payload, new DistributedCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1),
            SlidingExpiration = TimeSpan.FromMinutes(5)
        });
        db.Received().KeyExpire((RedisKey)"abs-lt-sld", TimeSpan.FromMinutes(1), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        // 4. Sliding + Absolute where advance leaves absRemaining < sliding
        await cache.SetAsync("cap-sld", payload, new DistributedCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
            SlidingExpiration = TimeSpan.FromMinutes(2)
        });
        time.Advance(TimeSpan.FromMinutes(4));
        db.ClearReceivedCalls();
        Encoding.UTF8.GetString(cache.Get("cap-sld")!).Should().Be("edge");
        db.Received().KeyExpire((RedisKey)"cap-sld", TimeSpan.FromMinutes(1), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        db.ClearReceivedCalls();
        await cache.RefreshAsync("cap-sld");
        await db.Received().HashGetAsync((RedisKey)"cap-sld", Arg.Is<RedisValue[]>(f => f.Length == 2), Arg.Any<CommandFlags>());
        await db.Received().KeyExpireAsync((RedisKey)"cap-sld", TimeSpan.FromMinutes(1), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        // 5. Exact boundary absRemaining == TimeSpan.Zero deletes the Redis hash key
        time.Advance(TimeSpan.FromMinutes(1));
        cache.Get("cap-sld").Should().BeNull();
        store.ContainsKey("cap-sld").Should().BeFalse();

        // Also verify async deletion on exact boundary
        await cache.SetAsync("cap-async", payload, new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10) });
        time.Advance(TimeSpan.FromSeconds(10));
        (await cache.GetAsync("cap-async")).Should().BeNull();
        store.ContainsKey("cap-async").Should().BeFalse();

        // 6. Sliding <= 0 metadata (including negative ticks) does not trigger KeyExpire; empty metadata returns raw data if present
        store["zero-sld"] = new Dictionary<string, RedisValue>(StringComparer.Ordinal)
        {
            ["absexp"] = -1L,
            ["sldexp"] = 0L,
            ["data"] = payload
        };
        store["neg-sld"] = new Dictionary<string, RedisValue>(StringComparer.Ordinal)
        {
            ["absexp"] = -1L,
            ["sldexp"] = -5L,
            ["data"] = payload
        };
        db.ClearReceivedCalls();
        Encoding.UTF8.GetString(cache.Get("zero-sld")!).Should().Be("edge");
        Encoding.UTF8.GetString(cache.Get("neg-sld")!).Should().Be("edge");
        db.DidNotReceive().KeyExpire(Arg.Any<RedisKey>(), Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

        store["no-meta"] = new Dictionary<string, RedisValue>(StringComparer.Ordinal)
        {
            ["data"] = payload
        };
        Encoding.UTF8.GetString((await cache.GetAsync("no-meta"))!).Should().Be("edge");

        // 7. Short HashGet response (< 2 elements) returns null safely
        var shortDb = Substitute.For<IDatabase>();
        var shortMux = Substitute.For<IConnectionMultiplexer>();
        shortMux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(shortDb);
        shortDb.HashGet(Arg.Any<RedisKey>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>()).Returns([RedisValue.Null]);
        shortDb.HashGetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(new[] { RedisValue.Null }));
        var shortCache = new RedisDistributedCache(shortMux, Options.Create(new RedisCacheOptions()));
        shortCache.Get("short").Should().BeNull();
        (await shortCache.GetAsync("short")).Should().BeNull();
    }
}
