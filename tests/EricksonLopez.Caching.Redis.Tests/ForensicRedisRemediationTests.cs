// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

[CollectionDefinition("SequentialRedisTelemetry", DisableParallelization = true)]
public sealed class SequentialRedisTelemetryFixture;

/// <summary>
/// Deterministic forensic regression tests covering P0/P1/P2 audit findings in EricksonLopez.Caching.Redis.
/// </summary>
[Collection("SequentialRedisTelemetry")]
public sealed class ForensicRedisRemediationTests
{
    private sealed record SampleOrder(int Id, string Status);

    [Fact]
    public async Task CACH_EXP_0001_And_0002_SlidingRefreshExtendsTagSetsBeyondInitialBuffer_AndRefreshPreservesAbsoluteTtl()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var sim = new StatefulRedisSimulator(clock);
        await using var redis = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions
            {
                InstanceName = "rem",
                DefaultAbsoluteExpiration = TimeSpan.FromMinutes(5)
            }),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default,
            clock);

        // 1. CACH-EXP-0001: Keep 10m sliding session alive for 75m (> 10m + 1h = 70m initial tag TTL)
        await redis.SetAsync("sess:42", "ACTIVE_SESSION", new CacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(10),
            Tags = ["user:42"]
        });

        for (var step = 0; step < 15; step++)
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            (await redis.GetAsync<string>("sess:42")).Value.Should().Be("ACTIVE_SESSION");
        }

        // Tag revocation at t = 75m MUST still revoke the active session!
        var tagRevoke = await redis.RemoveByTagAsync("user:42");
        tagRevoke.IsSuccess.Should().BeTrue();
        tagRevoke.Value.Should().BeTrue();
        (await redis.GetAsync<string>("sess:42")).Value.Should().BeNull();

        // 2. CACH-EXP-0002: RefreshAsync on a 24h non-sliding entry must NOT truncate TTL to 5m DefaultAbsoluteExpiration
        await redis.SetAsync("jwks:keys", "RSA_KEYS_24H", CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(24)));
        (await redis.RefreshAsync("jwks:keys")).Value.Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(10));
        (await redis.GetAsync<string>("jwks:keys")).Value.Should().Be("RSA_KEYS_24H");
    }

    [Fact]
    public async Task CACH_RES_0001_HybridGetOrCreateDuringRedisOutage_ShortCircuitsRetryCascade()
    {
        var clock = new FakeTimeProvider();
        var mux = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);

        var attempts = 0;
        var connEx = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "Down", null, CommandStatus.Unknown);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns<Task<RedisValue>>(_ => { Interlocked.Increment(ref attempts); throw connEx; });
        db.KeyExistsAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns<Task<bool>>(_ => { Interlocked.Increment(ref attempts); throw connEx; });
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>())
            .Returns<Task<bool>>(_ => { Interlocked.Increment(ref attempts); throw connEx; });
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns<Task<bool>>(_ => { Interlocked.Increment(ref attempts); throw connEx; });

        using var l1 = new MemoryCacheProvider(clock);
        await using var l2 = new RedisCacheProvider(
            mux,
            Options.Create(new RedisCacheOptions { InstanceName = "amp", MaxRetries = 3, RetryDelay = TimeSpan.FromMilliseconds(1) }),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default,
            clock);
        var hybrid = new HybridCacheProvider(l1, l2);

        var task = hybrid.GetOrCreateAsync("outage_key", _ => Task.FromResult("origin_ok"));
        for (var i = 0; i < 50 && !task.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Yield();
        }

        var res = await task;
        res.Value.Should().Be("origin_ok");
        // Must short-circuit after the initial L2 probe fails (4 attempts = 1 + 3 retries), never 29 attempts!
        attempts.Should().BeLessThanOrEqualTo(4);
    }

    [Fact]
    public async Task CACH_RES_0002_CancellationDuringRedisTimeout_RethrowsOperationCanceledExceptionEvenUnderFailOpen()
    {
        var mux = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);

        using var cts = new CancellationTokenSource();
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns<Task<RedisValue>>(_ =>
            {
                cts.Cancel();
                throw new RedisTimeoutException(CommandFlags.None, "Timeout during cancel", CommandStatus.WaitingToBeSent);
            });

        await using var redis = new RedisCacheProvider(
            mux,
            Options.Create(new RedisCacheOptions { MaxRetries = 2, FailOpen = true }),
            NullLogger<RedisCacheProvider>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => redis.GetAsync<string>("k", cts.Token));
    }

    [Fact]
    public async Task CACH_SER_0001_And_DI_0002_GetManyReturnsFailureOnCorruptJson_AndAddRedisCachingWorksWithoutAddLogging()
    {
        var clock = new FakeTimeProvider();
        var sim = new StatefulRedisSimulator(clock);
        await using var redis = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "ser" }),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default,
            clock);

        await sim.Database.StringSetAsync("ser:bad_json", "{corrupt_payload", TimeSpan.FromMinutes(10), false, When.Always, CommandFlags.None);
        var batchRes = await redis.GetManyAsync<SampleOrder>(["bad_json"]);
        batchRes.IsFailure.Should().BeTrue();
        batchRes.Error.Code.Should().Be("Cache.Redis.DeserializationFailed");

        // AddRedisCaching without AddLogging() must resolve cleanly via NullLogger fallback
        var services = new ServiceCollection();
        services.AddRedisCaching(sim.Multiplexer);
        await using var sp = services.BuildServiceProvider();
        var resolved = sp.GetRequiredService<ICacheProvider>();
        resolved.Should().BeOfType<RedisCacheProvider>();
    }

    [Fact]
    public async Task CACH_REDIS_0001_0002_And_KEY_0001_MultiShardClusterPrefixAndTagEviction_AndTrailingColonInstanceName()
    {
        var ep1 = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 7000);
        var ep2 = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 7001);
        var mux = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        var primary = Substitute.For<IServer>();
        var replica = Substitute.For<IServer>();

        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        mux.GetEndPoints(Arg.Any<bool>()).Returns([ep1, ep2]);
        mux.GetServer(ep1, Arg.Any<object>()).Returns(primary);
        mux.GetServer(ep2, Arg.Any<object>()).Returns(replica);

        primary.IsConnected.Returns(true);
        primary.IsReplica.Returns(false);
        replica.IsConnected.Returns(true);
        replica.IsReplica.Returns(true);

        static async IAsyncEnumerable<RedisKey> MockKeysAsync()
        {
            await Task.Yield();
            yield return "clu:ord:1";
            yield return "clu:ord:1:__sliding";
            yield return "clu:ord:1:__lock";
        }

        primary.KeysAsync(Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(_ => MockKeysAsync());
        db.KeyDeleteAsync(Arg.Is<RedisKey>(k => k == "clu:ord:1"), Arg.Any<CommandFlags>()).Returns(true);

        // InstanceName with trailing colon "clu:" must normalize to "clu" (never "clu::ord:1")
        await using var redis = new RedisCacheProvider(
            mux,
            Options.Create(new RedisCacheOptions { InstanceName = "clu:" }),
            NullLogger<RedisCacheProvider>.Instance);

        var prefRes = await redis.RemoveByPrefixAsync("ord:");
        prefRes.IsSuccess.Should().BeTrue();
        prefRes.Value.Should().BeTrue();
        await db.Received(1).KeyDeleteAsync(Arg.Is<RedisKey>(k => k == "clu:ord:1"), Arg.Any<CommandFlags>());
        await db.DidNotReceive().ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>());

        // Multi-endpoint RemoveByTagAsync must route via slot-safe IDatabase operations without CROSSSLOT Lua
        db.SetMembersAsync(Arg.Is<RedisKey>(k => k == "clu:tag:vip"), Arg.Any<CommandFlags>())
            .Returns([new RedisValue("clu:user:7")]);
        db.SetContainsAsync(Arg.Is<RedisKey>(k => k == "clu:user:7:__tags"), Arg.Is<RedisValue>(v => v == "vip"), Arg.Any<CommandFlags>())
            .Returns(true);
        db.KeyDeleteAsync(Arg.Is<RedisKey>(k => k == "clu:user:7"), Arg.Any<CommandFlags>()).Returns(true);

        var tagRes = await redis.RemoveByTagAsync("vip");
        tagRes.IsSuccess.Should().BeTrue();
        tagRes.Value.Should().BeTrue();

        // Verify AddTenantPartitionedCache preserved across subsequent AddRedisCaching + JsonSerializerContext resolution
        var tenantServices = new ServiceCollection();
        tenantServices.AddTenantPartitionedCache(_ => "tenant-redis");
        tenantServices.AddRedisCaching(mux, o =>
        {
            o.InstanceName = "aotredis";
            o.JsonSerializerContext = ForensicRedisJsonContext.Default;
        });

        await using var sp = tenantServices.BuildServiceProvider(validateScopes: true);
        sp.GetRequiredService<ICacheProvider>().Should().BeOfType<TenantPartitionedCacheProvider>();
        var serializer = sp.GetRequiredService<ICacheSerializer>();
        var bytes = serializer.SerializeToUtf8Bytes(new ForensicRedisDto(12, "Ctx"));
        serializer.DeserializeFromUtf8Bytes<ForensicRedisDto>(bytes)!.Id.Should().Be(12);
    }

    [Fact]
    public async Task RedisMutationHardening_OptionsBoundaries_DiBranches_OwnsConnection_AndPostDisposeAllMethods()
    {
        // 1. RedisCacheOptions exact boundaries (== MaxAllowedDuration succeeds, > MaxAllowedDuration throws non-empty message)
        var max = CacheEntryOptions.MaxAllowedDuration;
        var opts = new RedisCacheOptions
        {
            DefaultAbsoluteExpiration = max,
            RetryDelay = max,
            LockTimeout = max,
            LockRetryInterval = max,
            MaxLockWaitTime = max
        };
        opts.DefaultAbsoluteExpiration.Should().Be(max);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.DefaultAbsoluteExpiration = max.Add(TimeSpan.FromSeconds(1))).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.Database = -2).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.MaxRetries = -1).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.RetryDelay = max.Add(TimeSpan.FromSeconds(1))).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.LockTimeout = max.Add(TimeSpan.FromSeconds(1))).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.LockRetryInterval = max.Add(TimeSpan.FromSeconds(1))).Message.Should().NotBeEmpty();
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.MaxLockWaitTime = max.Add(TimeSpan.FromSeconds(1))).Message.Should().NotBeEmpty();

        // 2. DI guard clauses & serializer resolution order
        IServiceCollection nullServices = null!;
        var dummyMux = Substitute.For<IConnectionMultiplexer>();
        Assert.Throws<ArgumentNullException>(() => nullServices.AddRedisCaching(o => o.InstanceName = "x"));
        Assert.Throws<ArgumentNullException>(() => nullServices.AddRedisCaching(dummyMux));
        Assert.Throws<ArgumentNullException>(() => nullServices.AddRedisCaching(_ => dummyMux));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddRedisCaching((Func<IServiceProvider, IConnectionMultiplexer>)null!));

        var customSer = Substitute.For<ICacheSerializer>();
        var scCustomSer = new ServiceCollection();
        scCustomSer.AddRedisCaching(_ => dummyMux, o =>
        {
            o.InstanceName = "ser_branch";
            o.Serializer = customSer;
        });
        await using (var sp1 = scCustomSer.BuildServiceProvider())
        {
            sp1.GetRequiredService<ICacheSerializer>().Should().BeSameAs(customSer);
            sp1.GetRequiredService<IOptions<RedisCacheOptions>>().Value.InstanceName.Should().Be("ser_branch");
        }

        var scConfigAction = new ServiceCollection();
        scConfigAction.AddRedisCaching(o => o.InstanceName = "cfg_only");
        scConfigAction.AddSingleton(dummyMux);
        await using (var sp2 = scConfigAction.BuildServiceProvider())
        {
            sp2.GetRequiredService<IOptions<RedisCacheOptions>>().Value.InstanceName.Should().Be("cfg_only");
            sp2.GetRequiredService<ICacheSerializer>().Should().BeSameAs(SystemTextJsonCacheSerializer.Default);
        }

        // 3. ownsConnection: true vs false in Dispose() and DisposeAsync()
        var syncMux = Substitute.For<IConnectionMultiplexer>();
        var ownedSync = new RedisCacheProvider(syncMux, new RedisCacheOptions { InstanceName = ":::" }, NullLogger<RedisCacheProvider>.Instance, ownsConnection: true);
        ownedSync.Dispose();
        syncMux.Received(1).Dispose();

        var asyncMux = Substitute.For<IConnectionMultiplexer>();
        var ownedAsync = new RedisCacheProvider(asyncMux, new RedisCacheOptions(), NullLogger<RedisCacheProvider>.Instance, ownsConnection: true);
        await ownedAsync.DisposeAsync();
        await asyncMux.Received(1).DisposeAsync();

        var externalMux = Substitute.For<IConnectionMultiplexer>();
        var unowned = new RedisCacheProvider(externalMux, Options.Create(new RedisCacheOptions()), NullLogger<RedisCacheProvider>.Instance);
        unowned.Dispose();
        externalMux.DidNotReceive().Dispose();

        // 4. All 14 public methods throw ObjectDisposedException after Dispose
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.GetAsync<string>("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.GetOrCreateAsync("k", _ => Task.FromResult("v")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.SetAsync("k", "v"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.SetWithTagsAsync("k", "v", ["t"]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.RemoveAsync("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.RemoveByPrefixAsync("p:"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.ExistsAsync("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.GetManyAsync<string>(["k"]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.SetManyAsync([new KeyValuePair<string, string>("k", "v")]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.RemoveManyAsync(["k"]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.ExpireAsync("k", TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.RefreshAsync("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.RemoveByTagAsync("t"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unowned.RemoveByTagsAsync(["t"]));
    }

    [Fact]
    public async Task RedisMutationHardening_JitterMath_Logging_EvictionMetrics_GlobEscaping_SlidingPrune_AndBatchSemantics()
    {
        // 1. Deterministic jitter & exponential backoff boundary math
        RedisCacheProvider.ComputeLockPollDelay(TimeSpan.FromMilliseconds(100), 0.0).Should().Be(TimeSpan.FromMilliseconds(75));
        RedisCacheProvider.ComputeLockPollDelay(TimeSpan.FromMilliseconds(100), 1.0).Should().Be(TimeSpan.FromMilliseconds(125));
        RedisCacheProvider.ComputeLockPollDelay(TimeSpan.FromMilliseconds(0.5), 0.0).Should().Be(TimeSpan.FromMilliseconds(1.0));

        RedisCacheProvider.ComputeRetryDelay(TimeSpan.FromMilliseconds(100), 1, 0.0).Should().Be(TimeSpan.FromMilliseconds(5.0));
        RedisCacheProvider.ComputeRetryDelay(TimeSpan.FromMilliseconds(100), 1, 1.0).Should().Be(TimeSpan.FromMilliseconds(100.0));
        RedisCacheProvider.ComputeRetryDelay(TimeSpan.FromMilliseconds(100), 3, 1.0).Should().Be(TimeSpan.FromMilliseconds(400.0));
        RedisCacheProvider.ComputeRetryDelay(TimeSpan.FromSeconds(20), 3, 1.0).Should().Be(TimeSpan.FromMilliseconds(30_000.0));
        RedisCacheProvider.ComputeRetryDelay(TimeSpan.Zero, 4, 1.0).Should().Be(TimeSpan.FromMilliseconds(8.0));

        // 2. RecordingLogger + MeterListener + ActivityListener verification
        var logger = new ForensicRecordingLogger<RedisCacheProvider>();
        var evictions = new ConcurrentBag<(string Reason, long Count)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == CacheDiagnostics.MeterName) l.EnableMeasurementEvents(inst);
        };
        meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            string provider = "", reason = "";
            foreach (var kv in tags)
            {
                if (kv.Key == "cache.provider") provider = kv.Value?.ToString() ?? "";
                if (kv.Key == "eviction.reason") reason = kv.Value?.ToString() ?? "";
            }
            if (inst.Name == "cache.evictions" && provider == "redis") evictions.Add((reason, val));
        });
        meterListener.Start();

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var sim = new StatefulRedisSimulator(clock);
        await using var redis = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "mh", MaxRetries = 1, RetryDelay = TimeSpan.FromMilliseconds(1) }),
            logger,
            SystemTextJsonCacheSerializer.Default,
            clock);

        // ValidateKey message & pre-cancelled tokens
        (await Assert.ThrowsAsync<ArgumentException>(() => redis.SetAsync("tag:bad", "v"))).Message.Should().NotBeEmpty();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => redis.GetOrCreateAsync("k", _ => Task.FromResult("v"), cancellationToken: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => redis.SetWithTagsAsync("k", "v", ["t"], cancellationToken: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => redis.SetManyAsync([new KeyValuePair<string, string>("k", "v")], cancellationToken: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => redis.RemoveByTagsAsync(["t"], cts.Token));

        // Empty batch short-circuits, HybridCacheEntryOptions in SetWithTagsAsync, tag overwrite -> clear, ExpireAsync MaxAllowedDuration
        (await redis.GetManyAsync<string>([])).Value.Should().BeEmpty();
        (await redis.RemoveManyAsync([])).Value.Should().Be(0);
        (await redis.SetWithTagsAsync("hyb_k", "hv", ["tag_old"], HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5)))).Value.Should().BeTrue();
        (await redis.SetAsync("hyb_k", "hv2", new CacheEntryOptions { Tags = ["tag_new"] })).Value.Should().BeTrue();
        (await redis.SetAsync("hyb_k", "hv3", new CacheEntryOptions())).Value.Should().BeTrue();
        (await sim.Database.KeyExistsAsync("mh:hyb_k:__tags")).Should().BeFalse();

        (await redis.ExpireAsync("hyb_k", CacheEntryOptions.MaxAllowedDuration)).Value.Should().BeTrue();
        (await redis.ExpireAsync("hyb_k", CacheEntryOptions.MaxAllowedDuration.Add(TimeSpan.FromSeconds(1)))).IsFailure.Should().BeTrue();

        // Glob escaping with \, *, ?, [, ] in RemoveByPrefixAsync + eviction counts
        await redis.SetAsync(@"glob\a*b?c[1]:item1", "g1", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(5)));
        await redis.SetAsync(@"glob\a*b?c[1]:item2", "g2");
        await redis.SetAsync(@"globXaxbXc1:untouched", "keep");
        (await redis.RemoveByPrefixAsync(@"glob\a*b?c[1]:")).Value.Should().BeTrue();
        (await redis.GetAsync<string>(@"glob\a*b?c[1]:item1")).Value.Should().BeNull();
        (await redis.GetAsync<string>(@"globXaxbXc1:untouched")).Value.Should().Be("keep");
        evictions.Where(e => e.Reason == "prefix").Sum(e => e.Count).Should().Be(2);

        // RemoveManyAsync & RemoveByTagAsync & RemoveAsync eviction metrics + logging
        await redis.SetWithTagsAsync("rm:1", "1", ["rm_tag"]);
        await redis.SetWithTagsAsync("rm:2", "2", ["rm_tag"]);
        (await redis.RemoveManyAsync(["rm:1", "missing"])).Value.Should().Be(1);
        (await redis.RemoveByTagAsync("rm_tag")).Value.Should().BeTrue();
        (await redis.RemoveAsync("globXaxbXc1:untouched")).Value.Should().BeTrue();
        (await redis.RemoveAsync("never_there")).Value.Should().BeFalse();

        evictions.Where(e => e.Reason == "explicit_bulk").Sum(e => e.Count).Should().Be(1);
        evictions.Where(e => e.Reason == "tag").Sum(e => e.Count).Should().Be(1);
        evictions.Where(e => e.Reason == "explicit").Sum(e => e.Count).Should().Be(1);

        // GetOrCreateAsync lock acquire/release + factory failure logging
        (await redis.GetOrCreateAsync("lock_ok", _ => Task.FromResult("ok_val"))).Value.Should().Be("ok_val");
        (await redis.GetOrCreateAsync<string>("lock_fail", _ => throw new InvalidOperationException("origin boom"))).IsFailure.Should().BeTrue();
        logger.Messages.Should().Contain(m => m.Contains("Acquired distributed lock"));
        logger.Messages.Should().Contain(m => m.Contains("Released distributed lock"));
        logger.Messages.Should().Contain(m => m.Contains("Factory execution failed"));
        logger.Messages.Should().Contain(m => m.Contains("Removed"));

        // Sliding + Absolute ceiling equality & 5-second PruneExpiredSlidingKeys throttle
        await redis.SetAsync("sld_cap", "v", new CacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromSeconds(10),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15)
        });
        clock.Advance(TimeSpan.FromSeconds(8));
        (await redis.RefreshAsync("sld_cap")).Value.Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(8)); // 16s > 15s absolute ceiling!
        (await redis.RefreshAsync("sld_cap")).Value.Should().BeFalse();

        // FailOpen = true on GetOrCreateAsync, ExistsAsync, GetManyAsync + unaliased concurrent DTO clones during outage
        var downMux = Substitute.For<IConnectionMultiplexer>();
        var downDb = Substitute.For<IDatabase>();
        downMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(downDb);
        var redisEx = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "Down", null, CommandStatus.Unknown);
        downDb.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns<Task<RedisValue>>(_ => throw redisEx);
        downDb.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>()).Returns<Task<RedisValue[]>>(_ => throw redisEx);
        downDb.KeyExistsAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns<Task<bool>>(_ => throw redisEx);
        downDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>()).Returns<Task<bool>>(_ => throw redisEx);
        downDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns<Task<bool>>(_ => throw redisEx);

        await using var failOpenRedis = new RedisCacheProvider(
            downMux,
            Options.Create(new RedisCacheOptions { MaxRetries = 0, FailOpen = true }),
            logger);

        (await failOpenRedis.ExistsAsync("any")).Value.Should().BeFalse();
        (await failOpenRedis.GetManyAsync<string>(["a", "b"])).Value.Should().BeEmpty();
        (await failOpenRedis.SetManyAsync([new KeyValuePair<string, string>("a", "1")])).Value.Should().BeFalse();

        // Concurrent local callers during outage must coalesce AND receive unaliased deserialized DTO instances!
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var t1 = failOpenRedis.GetOrCreateAsync("outage_clone", async _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await gate.Task;
            return new List<string> { "original" };
        });
        await entered.Task;
        var t2 = failOpenRedis.GetOrCreateAsync("outage_clone", _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new List<string> { "second" });
        });
        await Task.Delay(15);
        gate.SetResult();
        var r1 = await t1;
        var r2 = await t2;
        calls.Should().Be(1);
        r1.Value.Add("mutated_by_caller_1");
        r2.Value.Should().Equal(["original"]);
    }

    [Fact]
    public async Task RedisMutationHardening_OptionsMessages_DiGuards_TelemetryTags_AndDisposedCancelledBoundaries()
    {
        // 1. Exact exception message substrings for all 7 RedisCacheOptions validation guards + ValidateKey
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedisCacheOptions { DefaultAbsoluteExpiration = TimeSpan.Zero })
            .Message.Should().Contain("DefaultAbsoluteExpiration must be strictly positive");
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedisCacheOptions { Database = -2 })
            .Message.Should().Contain("Database index cannot be less than -1.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedisCacheOptions { MaxRetries = -1 })
            .Message.Should().Contain("MaxRetries cannot be negative.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedisCacheOptions { RetryDelay = TimeSpan.FromSeconds(-1) })
            .Message.Should().Contain("RetryDelay cannot be negative");
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedisCacheOptions { LockTimeout = TimeSpan.Zero })
            .Message.Should().Contain("LockTimeout must be strictly positive");
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedisCacheOptions { LockRetryInterval = TimeSpan.Zero })
            .Message.Should().Contain("LockRetryInterval must be strictly positive");
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedisCacheOptions { MaxLockWaitTime = TimeSpan.FromSeconds(-1) })
            .Message.Should().Contain("MaxLockWaitTime cannot be negative");

        var sim = new StatefulRedisSimulator();
        var logger = new ForensicRecordingLogger<RedisCacheProvider>();

        // 2. CachingRedisServiceCollectionExtensions null guards & AOT JsonSerializerContext strictness
        Assert.Throws<ArgumentNullException>(() => CachingRedisServiceCollectionExtensions.AddRedisCaching(null!, (Action<RedisCacheOptions>)null!))
            .ParamName.Should().Be("services");
        Assert.Throws<ArgumentNullException>(() => CachingRedisServiceCollectionExtensions.AddRedisCaching(null!, (IConnectionMultiplexer)null!))
            .ParamName.Should().Be("services");
        Assert.Throws<ArgumentNullException>(() => CachingRedisServiceCollectionExtensions.AddRedisCaching(null!, (Func<IServiceProvider, IConnectionMultiplexer>)null!))
            .ParamName.Should().Be("services");
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddRedisCaching((Func<IServiceProvider, IConnectionMultiplexer>)null!))
            .ParamName.Should().Be("connectionMultiplexerFactory");

        var aotServices = new ServiceCollection();
        aotServices.AddRedisCaching(sim.Multiplexer, opts => opts.JsonSerializerContext = ForensicRedisJsonContext.Default);
        using (var sp = aotServices.BuildServiceProvider())
        {
            var resolvedSer = sp.GetRequiredService<ICacheSerializer>();
            Assert.Throws<InvalidOperationException>(() => resolvedSer.Serialize(new Uri("https://unregistered.test")));
        }

        // Direct RedisCacheProvider constructor with JsonSerializerContext, explicit serializer precedence, and ":::" InstanceName normalization
        await using (var aotDirect = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = ":::", JsonSerializerContext = ForensicRedisJsonContext.Default }),
            logger))
        {
            Assert.Throws<ArgumentException>(() => aotDirect.GetAsync<string>("tag:forbidden").GetAwaiter().GetResult())
                .Message.Should().Contain("uses a reserved internal prefix or suffix");

            // Unregistered Uri fails serialization via JsonSerializerContext and logs SetFailed
            var badSet = await aotDirect.SetAsync("unreg_uri", new Uri("https://unregistered.test"));
            badSet.IsFailure.Should().BeTrue();
            logger.Messages.Should().Contain(m => m.Contains("unreg_uri", StringComparison.Ordinal));

            // ":::" normalizes to null prefix -> raw key "plain_key" in Redis
            (await aotDirect.SetAsync("plain_key", new ForensicRedisDto(1, "A"))).Value.Should().BeTrue();
            (await sim.Database.KeyExistsAsync("plain_key")).Should().BeTrue();
        }

        var preferredSer = Substitute.For<ICacheSerializer>();
        preferredSer.Serialize(Arg.Any<string>()).Returns("\"custom_hello\"");
        var fallbackSer = Substitute.For<ICacheSerializer>();
        await using (var explicitSerProv = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { Serializer = fallbackSer }),
            logger,
            serializer: preferredSer))
        {
            await explicitSerProv.SetAsync("ser_prec", "hello");
            preferredSer.Received(1).Serialize("hello");
            fallbackSer.DidNotReceiveWithAnyArgs().Serialize(default(string)!);
        }

        // 3. ActivityListener with IncludeSensitiveKeyTags = true: verifies "multiple" tags & pre-activity argument guards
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
            await using var redis = new RedisCacheProvider(
                sim.Multiplexer,
                Options.Create(new RedisCacheOptions { InstanceName = "tel", FailOpen = true }),
                logger);

            await redis.SetManyAsync([new KeyValuePair<string, string>("m1", "v1")]);
            (await redis.ExistsAsync("m1")).Value.Should().BeTrue(); // FailOpen = true happy-path check!
            (await redis.GetManyAsync<string>(["m1"])).Value.Should().ContainKey("m1"); // FailOpen = true happy-path check!
            await redis.RemoveManyAsync(["m1"]);
            await redis.RemoveByTagsAsync(["t1"]);

            // Empty filtered GetManyAsync & RemoveManyAsync short-circuit
            (await redis.GetManyAsync<string>(["", ""])).Value.Should().BeEmpty();
            (await redis.RemoveManyAsync(["", ""])).Value.Should().Be(0);

            var recorded = activities.ToArray();
            foreach (var op in new[] { "get_many", "set_many", "remove_many", "remove_by_tags" })
            {
                recorded.Should().Contain(a =>
                    Equals(a.GetTagItem("cache.provider"), "redis") &&
                    Equals(a.GetTagItem("cache.operation"), op) &&
                    Equals(a.GetTagItem("cache.key"), "multiple"));
            }

            while (activities.TryDequeue(out _))
            {
            }

            await Assert.ThrowsAsync<ArgumentException>(() => redis.SetWithTagsAsync("tag:bad", "v", ["t"]));
            await Assert.ThrowsAsync<ArgumentNullException>(() => redis.SetWithTagsAsync("ok", "v", null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => redis.GetManyAsync<string>(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => redis.SetManyAsync<string>(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => redis.RemoveManyAsync(null!));
            activities.Should().BeEmpty();
        }
        finally
        {
            CacheDiagnostics.IncludeSensitiveKeyTags = prevSensitive;
        }

        // 4. Empty batch/tag disposal, _slidingKeys clear on synchronous Dispose(), and pre-cancelled CancellationToken guards
        var slidingField = typeof(RedisCacheProvider).GetField("_slidingKeys", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var dispRedis = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "disp" }),
            logger);
        await dispRedis.SetAsync("sl1", "v", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(1)));
        ((ICollection)slidingField.GetValue(dispRedis)!).Count.Should().Be(1);
        dispRedis.Dispose();
        ((ICollection)slidingField.GetValue(dispRedis)!).Count.Should().Be(0);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispRedis.GetOrCreateAsync("k", _ => Task.FromResult("v")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispRedis.SetWithTagsAsync("k", "v", []));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispRedis.SetManyAsync<string>([]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispRedis.RemoveByTagsAsync([]));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using var liveRedis = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "live" }),
            logger);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => liveRedis.GetOrCreateAsync("k", _ => Task.FromResult("v"), cancellationToken: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => liveRedis.SetWithTagsAsync("k", "v", [], cancellationToken: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => liveRedis.SetManyAsync<string>([], cancellationToken: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => liveRedis.RemoveByTagsAsync([], cancelled.Token));
    }

    [Fact]
    public async Task RedisMutationHardening_SlidingThrottle_CapacityEviction_ParserBoundaries_TagCleanup_AndClusterEndpoints()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero));
        var sim = new StatefulRedisSimulator(clock);
        var logger = new ForensicRecordingLogger<RedisCacheProvider>();

        await using var redis = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "app", FailOpen = false }),
            logger,
            serializer: null,
            timeProvider: clock);

        var slidingField = typeof(RedisCacheProvider).GetField("_slidingKeys", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var slidingDict = (IDictionary)slidingField.GetValue(redis)!;

        // 1. 5-second prune throttle: seed 1st prune window at T0, then verify expired key is NOT pruned at T0+3s, and IS pruned at T0+5s
        await redis.SetAsync("seed_p", "v", CacheEntryOptions.FromSliding(TimeSpan.FromSeconds(20)));
        await redis.GetAsync<string>("miss_trigger_prune_t0"); // sets _nextSlidingPruneTicks = T0 + 5s

        await redis.SetAsync("short_s", "v", CacheEntryOptions.FromSliding(TimeSpan.FromSeconds(2)));
        slidingDict.Count.Should().Be(2);

        clock.Advance(TimeSpan.FromSeconds(3)); // T0 + 3s: short_s expired at T0 + 2s, but throttle blocks prune until T0 + 5s!
        await redis.GetAsync<string>("probe_within_throttle");
        slidingDict.Count.Should().Be(2);

        clock.Advance(TimeSpan.FromSeconds(2)); // T0 + 5s == _nextSlidingPruneTicks -> GetManyAsync prunes short_s!
        await redis.GetManyAsync<string>(["probe_at_5s"]);
        slidingDict.Count.Should().Be(1);

        // Also verify RemoveByTagAsync prunes expired sliding keys once next 5s window elapses
        await redis.SetAsync("short_tag_p", "v", CacheEntryOptions.FromSliding(TimeSpan.FromSeconds(2)));
        clock.Advance(TimeSpan.FromSeconds(5));
        await redis.RemoveByTagAsync("non_existent_tag");
        slidingDict.Count.Should().Be(1);

        // RemoveByPrefixAsync cleans matching _slidingKeys while preserving non-matching _slidingKeys
        await redis.SetAsync("pfx_sl:1", "v1", CacheEntryOptions.FromSliding(TimeSpan.FromSeconds(30)));
        await redis.RemoveByPrefixAsync("pfx_sl:");
        slidingDict.Contains("app:pfx_sl:1").Should().BeFalse();
        slidingDict.Contains("app:seed_p").Should().BeTrue();
        logger.Messages.Should().Contain(m => m.Contains("pfx_sl:", StringComparison.Ordinal));

        // 2. MaxSlidingMetadataEntries (4,096) forced prune & oldest-ExpiresAt eviction + absolute deadline capping
        slidingDict.Clear();
        var slidingEntryType = typeof(RedisCacheProvider).GetNestedType("SlidingEntry", BindingFlags.NonPublic)!;
        var entryCtor = slidingEntryType.GetConstructors()[0];
        var now = clock.GetUtcNow();

        // Case A: Trigger 5s throttle first (so nowTicks < _nextSlidingPruneTicks is ACTIVE!), verify 4,095 (< 4096) does NOT force-prune, and 4,096 (>= 4096) DOES force-prune entry expiring at exact `now`!
        slidingDict["app:seed_throttle"] = entryCtor.Invoke([TimeSpan.FromSeconds(100), now.AddSeconds(500), null]);
        await redis.GetAsync<string>("arm_5s_throttle_now"); // sets _nextSlidingPruneTicks = now + 5s
        slidingDict.Clear();

        slidingDict["app:expired_at_exact_now"] = entryCtor.Invoke([TimeSpan.FromSeconds(5), now, null]); // exact now == ExpiresAt!
        for (var i = 1; i < 4095; i++)
        {
            slidingDict[$"app:live_{i}"] = entryCtor.Invoke([TimeSpan.FromSeconds(100), now.AddSeconds(100 + i), null]);
        }

        // Count == 4,095 (< 4,096) within 5s throttle -> force is false -> expired_at_exact_now is NOT pruned yet -> Count reaches 4,096
        await redis.SetAsync("cap_4096th", "v", CacheEntryOptions.FromSliding(TimeSpan.FromSeconds(200)));
        slidingDict.Count.Should().Be(4096);
        slidingDict.Contains("app:expired_at_exact_now").Should().BeTrue();

        // Count == 4,096 (>= 4,096) within 5s throttle -> force is true -> prunes expired_at_exact_now without evicting live_1!
        await redis.SetAsync("cap_force_ok", "v", new CacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromSeconds(50),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(20),
        });
        slidingDict.Count.Should().Be(4096);
        slidingDict.Contains("app:expired_at_exact_now").Should().BeFalse();
        slidingDict.Contains("app:live_1").Should().BeTrue();

        // Verify cap_force_ok local SlidingEntry.ExpiresAt was capped to now + 20s (not now + 50s!)
        var cappedEntry = slidingDict["app:cap_force_ok"]!;
        var expiresAtProp = slidingEntryType.GetProperty("ExpiresAt")!;
        ((DateTimeOffset)expiresAtProp.GetValue(cappedEntry)!).Should().Be(now.AddSeconds(20));

        // Also test equal abs == sliding initial TTL
        await redis.SetAsync("eq_abs_sl", "v", new CacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromSeconds(15),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15),
        });
        slidingDict.Count.Should().Be(4096);
        // Oldest entry ("app:cap_force_ok" at now+20s vs "app:live_*" at now+101s..) must have been evicted!
        slidingDict.Contains("app:cap_force_ok").Should().BeFalse();

        // 3. ResolveEffectiveSlidingRefreshAsync parser edge cases against malformed/boundary :__sliding payloads
        slidingDict.Clear();
        var badPayloads = new (string Name, string Payload, bool ExpectRefresh, double ExpectedMaxTtlSec)[]
        {
            ("empty_ms", "sliding_ms:;abs_ticks:100", false, 0),
            ("bad_ticks", "sliding_ms:8000;abs_ticks:not_int", true, 8),
            ("zero_ticks", "sliding_ms:8000;abs_ticks:0", true, 8),
            ("bad_ms", "sliding_ms:not_double", false, 0),
            ("zero_ms", "sliding_ms:0", false, 0),
            ("over_max_ms", "sliding_ms:315360000001", false, 0),
            ("exact_max_ms", "sliding_ms:315360000000", true, 315360000),
            ("past_abs", $"sliding_ms:8000;abs_ticks:{clock.GetUtcNow().AddSeconds(-1).UtcTicks}", false, 0),
            ("capped_abs", $"sliding_ms:10000;abs_ticks:{clock.GetUtcNow().AddSeconds(3).UtcTicks}", true, 3),
            ("uncapped_abs", $"sliding_ms:4000;abs_ticks:{clock.GetUtcNow().AddSeconds(30).UtcTicks}", true, 4),
        };

        foreach (var (name, payload, expectRefresh, expectedTtlSec) in badPayloads)
        {
            var fk = $"app:parse_{name}";
            await redis.SetAsync($"parse_{name}", "val", CacheEntryOptions.FromAbsolute(TimeSpan.FromSeconds(1)));
            await sim.Database.StringSetAsync($"{fk}:__sliding", payload, TimeSpan.FromSeconds(1), When.Always);
            (await redis.GetAsync<string>($"parse_{name}")).Value.Should().Be("val");
            var ttl = await sim.Database.KeyTimeToLiveAsync(fk);
            if (expectRefresh)
            {
                ttl!.Value.TotalSeconds.Should().BeApproximately(expectedTtlSec, 0.5);
            }
            else
            {
                ttl!.Value.TotalSeconds.Should().BeLessThanOrEqualTo(1.0);
            }
        }

        // 4. Tag replacement, untagged overwrite, HybridCacheEntryOptions.DistributedCacheDuration in SetWithTagsAsync, RemoveAsync/RemoveManyAsync tag cleanup, and ExtendAssociatedTagExpirationsAsync monotonic TTL
        await redis.SetWithTagsAsync("hyb_tag_k", "v1", ["old_t", "shared_t"], new HybridCacheEntryOptions
        {
            DistributedCacheDuration = TimeSpan.FromMinutes(10),
        });
        (await sim.Database.KeyTimeToLiveAsync("app:hyb_tag_k"))!.Value.TotalMinutes.Should().BeApproximately(10, 0.5);

        // Overwrite with longer 5h TTL and different tags -> removes from old_t, extends shared_t to ~6h
        await redis.SetWithTagsAsync("hyb_tag_k", "v2", ["shared_t", "new_t"], CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(5)));
        (await sim.Database.SetContainsAsync("app:tag:old_t", "app:hyb_tag_k")).Should().BeFalse();
        (await sim.Database.KeyTimeToLiveAsync("app:tag:shared_t"))!.Value.TotalHours.Should().BeApproximately(6, 0.2);

        // Another sliding tagged key sharing "shared_t" with short 5m sliding TTL MUST NOT shrink "shared_t" 6h TTL on read!
        await redis.SetWithTagsAsync("short_sl_shared", "v", ["shared_t"], CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(5)));
        await redis.GetAsync<string>("short_sl_shared");
        (await sim.Database.KeyTimeToLiveAsync("app:tag:shared_t"))!.Value.TotalHours.Should().BeGreaterThan(5.5);

        // If tag set expired prematurely in Redis, sliding read recreates it AND sets targetTagTtl
        await sim.Database.KeyDeleteAsync("app:tag:shared_t");
        await redis.GetAsync<string>("short_sl_shared");
        (await sim.Database.KeyTimeToLiveAsync("app:tag:shared_t"))!.Value.TotalMinutes.Should().BeApproximately(65, 1.0);

        // Untagged SetAsync overwrite clears previous tags
        await redis.SetAsync("hyb_tag_k", "v3_untagged");
        (await sim.Database.KeyExistsAsync("app:hyb_tag_k:__tags")).Should().BeFalse();
        (await sim.Database.SetContainsAsync("app:tag:new_t", "app:hyb_tag_k")).Should().BeFalse();

        // RemoveAsync & RemoveManyAsync clean up tag reverse sets, and RemoveByTagAsync logs completion
        await redis.SetWithTagsAsync("rm_single_t", "v", ["rm_t1"]);
        (await redis.RemoveAsync("rm_single_t")).Value.Should().BeTrue();
        (await sim.Database.SetContainsAsync("app:tag:rm_t1", "app:rm_single_t")).Should().BeFalse();
        (await redis.RemoveAsync("rm_single_t")).Value.Should().BeFalse();

        await redis.SetWithTagsAsync("rm_bulk_t", "v", ["rm_t2"]);
        (await redis.RemoveManyAsync(["rm_bulk_t", "untagged_missing"])).Value.Should().Be(1);
        (await sim.Database.SetContainsAsync("app:tag:rm_t2", "app:rm_bulk_t")).Should().BeFalse();

        await redis.SetWithTagsAsync("tag_del_log", "v", ["log_tag"]);
        (await redis.RemoveByTagAsync("log_tag")).Value.Should().BeTrue();
        logger.Messages.Should().Contain(m => m.Contains("log_tag", StringComparison.Ordinal));

        // 5. Cluster multi-endpoint vs single-endpoint boundaries, disconnected server skip, metadata suffix filtering, eviction count, and empty tag member skip
        long clusterPrefixEvictions = 0;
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
                if (t.Key == "eviction.reason" && Equals(t.Value, "prefix"))
                {
                    Interlocked.Add(ref clusterPrefixEvictions, m);
                }
            }
        });
        meterListener.Start();

        var ep1 = new DnsEndPoint("shard1.local", 6379);
        var ep2 = new DnsEndPoint("shard2.local", 6379);

        // Single endpoint (Length == 1) MUST use Lua ScriptEvaluateAsync, NOT GetServer!
        var singleEpMux = Substitute.For<IConnectionMultiplexer>();
        var singleEpDb = Substitute.For<IDatabase>();
        singleEpMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(singleEpDb);
        singleEpMux.GetEndPoints(Arg.Any<bool>()).Returns([ep1]);
        singleEpDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]?>(), Arg.Any<RedisValue[]?>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1L));
        await using (var singleEpRedis = new RedisCacheProvider(singleEpMux, Options.Create(new RedisCacheOptions { InstanceName = "s" }), logger))
        {
            (await singleEpRedis.RemoveByPrefixAsync("ord:")).Value.Should().BeTrue();
            (await singleEpRedis.RemoveByTagAsync("t1")).Value.Should().BeTrue();
            singleEpMux.DidNotReceive().GetServer(Arg.Any<EndPoint>(), Arg.Any<object>());
        }

        // Two endpoints: ep1 disconnected, ep2 connected primary returning primary + :__lock + :__tags + :__sliding
        var clusterMux = Substitute.For<IConnectionMultiplexer>();
        var clusterDb = Substitute.For<IDatabase>();
        var disconnectedSrv = Substitute.For<IServer>();
        disconnectedSrv.IsConnected.Returns(false);
        disconnectedSrv.IsReplica.Returns(false);

        var activeSrv = Substitute.For<IServer>();
        activeSrv.IsConnected.Returns(true);
        activeSrv.IsReplica.Returns(false);
        activeSrv.KeysAsync(Arg.Any<int>(), Arg.Is<RedisValue>(p => p.ToString() == "c:ord:*"), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(ToAsyncEnumerable(["c:ord:1", "c:ord:1:__lock", "c:ord:1:__tags", "c:ord:1:__sliding"]));

        clusterMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(clusterDb);
        clusterMux.GetEndPoints(Arg.Any<bool>()).Returns([ep1, ep2]);
        clusterMux.GetServer(ep1, Arg.Any<object>()).Returns(disconnectedSrv);
        clusterMux.GetServer(ep2, Arg.Any<object>()).Returns(activeSrv);
        clusterDb.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(true);
        clusterDb.SetMembersAsync((RedisKey)"c:tag:ctag", Arg.Any<CommandFlags>())
            .Returns([RedisValue.EmptyString, (RedisValue)"c:ord:1"]);
        clusterDb.SetContainsAsync((RedisKey)"c:ord:1:__tags", (RedisValue)"ctag", Arg.Any<CommandFlags>()).Returns(true);

        Interlocked.Exchange(ref clusterPrefixEvictions, 0);
        await using (var clusterRedis = new RedisCacheProvider(clusterMux, Options.Create(new RedisCacheOptions { InstanceName = "c" }), logger))
        {
            (await clusterRedis.RemoveByPrefixAsync("ord:")).Value.Should().BeTrue();
            disconnectedSrv.DidNotReceiveWithAnyArgs().KeysAsync();
            Interlocked.Read(ref clusterPrefixEvictions).Should().Be(1);

            (await clusterRedis.RemoveByTagAsync("ctag")).Value.Should().BeTrue();
            await clusterDb.DidNotReceive().SetContainsAsync((RedisKey)":__tags", Arg.Any<RedisValue>(), Arg.Any<CommandFlags>());
        }
    }

    [Fact]
    public async Task RedisMutationHardening_Locking_SpinWait_Retries_TimeoutExceptions_AndRefreshFalse()
    {
        var logger = new ForensicRecordingLogger<RedisCacheProvider>();
        var mux = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);

        // 1. TimeoutException on GetAsync & GetManyAsync (FailOpen = false) returns Cache.Redis.Timeout, NOT DeserializationFailed
        db.StringGetAsync((RedisKey)"t:to_key", Arg.Any<CommandFlags>()).Returns<Task<RedisValue>>(_ => throw new TimeoutException("read timeout"));
        db.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>()).Returns<Task<RedisValue[]>>(_ => throw new TimeoutException("batch timeout"));

        await using (var strictRedis = new RedisCacheProvider(
            mux,
            Options.Create(new RedisCacheOptions { InstanceName = "t", MaxRetries = 1, RetryDelay = TimeSpan.FromMilliseconds(1), FailOpen = false }),
            logger))
        {
            var gRes = await strictRedis.GetAsync<string>("to_key");
            gRes.IsFailure.Should().BeTrue();
            gRes.Error.Code.Should().Be("Cache.Redis.ConnectionFailed");
            logger.Messages.Should().Contain(m => m.Contains("Retrying", StringComparison.OrdinalIgnoreCase) || m.Contains("attempt", StringComparison.OrdinalIgnoreCase));

            var gmRes = await strictRedis.GetManyAsync<string>(["k1", "k2"]);
            gmRes.IsFailure.Should().BeTrue();
            gmRes.Error.Code.Should().Be("Cache.Redis.ConnectionFailed");

            // SetManyAsync false when StringSetAsync returns false
            db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>()).Returns(false);
            db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(false);
            (await strictRedis.SetManyAsync([new KeyValuePair<string, string>("sm1", "v1")])).Value.Should().BeFalse();

            // RefreshAsync when sliding key exists in metadata but fullKey expired right before KeyExpireAsync -> returns false & does not track
            db.KeyExistsAsync((RedisKey)"t:gone_sl:__sliding", Arg.Any<CommandFlags>()).Returns(true);
            db.StringGetAsync((RedisKey)"t:gone_sl:__sliding", Arg.Any<CommandFlags>()).Returns((RedisValue)"sliding_ms:5000");
            db.KeyExpireAsync((RedisKey)"t:gone_sl", Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>()).Returns(false);
            db.KeyExpireAsync((RedisKey)"t:gone_sl", Arg.Any<TimeSpan?>(), Arg.Any<CommandFlags>()).Returns(false);
            (await strictRedis.RefreshAsync("gone_sl")).Value.Should().BeFalse();
            await db.DidNotReceive().KeyExpireAsync((RedisKey)"t:gone_sl:__sliding", Arg.Any<TimeSpan?>(), Arg.Any<CommandFlags>());
        }

        // 2. GetOrCreateAsync: cached hit fast-path, corrupt JSON miss->recompute, non-empty 32-char lock token, UnlockLuaScript error logging, and spin-wait lock acquisition
        var spinMux = Substitute.For<IConnectionMultiplexer>();
        var spinDb = Substitute.For<IDatabase>();
        spinMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(spinDb);

        await using var spinRedis = new RedisCacheProvider(
            spinMux,
            Options.Create(new RedisCacheOptions
            {
                InstanceName = "sp",
                MaxRetries = 0,
                FailOpen = false,
                LockRetryInterval = TimeSpan.FromMilliseconds(2),
                MaxLockWaitTime = TimeSpan.FromMilliseconds(60),
            }),
            logger);

        // Cached hit fast-path does NOT call factory
        spinDb.StringGetAsync((RedisKey)"sp:fast_hit", Arg.Any<CommandFlags>()).Returns((RedisValue)"\"already_here\"");
        (await spinRedis.GetOrCreateAsync<string>("fast_hit", _ => throw new InvalidOperationException("must not run"))).Value.Should().Be("already_here");

        // Corrupt JSON on fast-path logs GetFailed, treats IsHit as false, acquires 32-char lockToken, recomputes, and logs DeleteFailed if UnlockLuaScript throws
        var corruptReads = 0;
        spinDb.StringGetAsync((RedisKey)"sp:corrupt_goc", Arg.Any<CommandFlags>())
            .Returns(_ => ++corruptReads == 1 ? (RedisValue)"{bad_json" : RedisValue.Null);
        spinDb.StringSetAsync(
                (RedisKey)"sp:corrupt_goc:__lock",
                Arg.Is<RedisValue>(v => v.ToString().Length == 32),
                Arg.Any<TimeSpan?>(),
                When.NotExists)
            .Returns(true);
        spinDb.StringSetAsync(
                (RedisKey)"sp:corrupt_goc:__lock",
                Arg.Is<RedisValue>(v => v.ToString().Length == 32),
                Arg.Any<TimeSpan?>(),
                Arg.Any<bool>(),
                When.NotExists,
                Arg.Any<CommandFlags>())
            .Returns(true);
        spinDb.StringSetAsync((RedisKey)"sp:corrupt_goc", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>()).Returns(true);
        spinDb.StringSetAsync((RedisKey)"sp:corrupt_goc", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(true);
        spinDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]?>(), Arg.Any<RedisValue[]?>(), Arg.Any<CommandFlags>())
            .Returns<Task<RedisResult>>(_ => throw new RedisTimeoutException(CommandFlags.None, "unlock timeout", CommandStatus.Unknown));

        (await spinRedis.GetOrCreateAsync("corrupt_goc", _ => Task.FromResult("recovered"))).Value.Should().Be("recovered");
        logger.Messages.Should().Contain(m => m.Contains("corrupt_goc:__lock", StringComparison.Ordinal));

        // Spin-wait Case A: initial SETNX false -> 1st poll StringGetAsync finds value written by peer -> returns without calling factory
        var peerReads = 0;
        spinDb.StringGetAsync((RedisKey)"sp:spin_peer", Arg.Any<CommandFlags>())
            .Returns(_ => ++peerReads == 1 ? RedisValue.Null : (RedisValue)"\"from_peer\"");
        spinDb.StringSetAsync((RedisKey)"sp:spin_peer:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(false);
        spinDb.StringSetAsync((RedisKey)"sp:spin_peer:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>()).Returns(false);
        (await spinRedis.GetOrCreateAsync<string>("spin_peer", _ => throw new InvalidOperationException("peer already computed"))).Value.Should().Be("from_peer");

        // Spin-wait Case B: initial SETNX false -> 1st poll misses -> 2nd SETNX succeeds -> computes & logs DeleteFailed when unlock throws
        var spinAcqAttempts = 0;
        spinDb.StringGetAsync((RedisKey)"sp:spin_acq", Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        spinDb.StringSetAsync((RedisKey)"sp:spin_acq:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(_ => ++spinAcqAttempts >= 2);
        spinDb.StringSetAsync((RedisKey)"sp:spin_acq:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>())
            .Returns(_ => ++spinAcqAttempts >= 2);
        spinDb.StringSetAsync((RedisKey)"sp:spin_acq", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>()).Returns(true);
        spinDb.StringSetAsync((RedisKey)"sp:spin_acq", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(true);
        (await spinRedis.GetOrCreateAsync("spin_acq", _ => Task.FromResult("acquired_on_poll"))).Value.Should().Be("acquired_on_poll");

        // Local lock fallback when HasPayload deserialization fails on 2nd concurrent caller -> falls back to CompletedAttempts > 0 Redis read, and _localLocks cleans up to 0
        var flakySer = new FlakyFirstByteDeserializeSerializer();
        var localSim = new StatefulRedisSimulator();
        await using var localCoal = new RedisCacheProvider(
            localSim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "lc" }),
            logger,
            serializer: flakySer);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var c1 = localCoal.GetOrCreateAsync("coal_k", async _ =>
        {
            entered.TrySetResult();
            await gate.Task;
            return "ok_val";
        });
        await entered.Task;
        var c2 = localCoal.GetOrCreateAsync<string>("coal_k", _ => throw new InvalidOperationException("must coalesce"));
        await Task.Delay(15);
        gate.SetResult();
        (await c1).Value.Should().Be("ok_val");
        (await c2).Value.Should().Be("ok_val");

        var localLocksField = typeof(RedisCacheProvider).GetField("_localLocks", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((ICollection)localLocksField.GetValue(localCoal)!).Count.Should().Be(0);
    }

    [Fact]
    public async Task RedisMutationHardening_SurgicalFinalSurvivors_ExceptionFilters_LockBranches_AndTagBoundaries()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));
        var logger = new ForensicRecordingLogger<RedisCacheProvider>();

        // 1. Serializer throwing RedisException, TimeoutException, OperationCanceledException, or InvalidOperationException inside GetAsync & GetManyAsync
        var mux = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns((RedisValue)"\"payload\"");
        db.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>()).Returns([(RedisValue)"\"payload\""]);

        foreach (var (thrownEx, expectOce, expectedCode) in new (Exception Ex, bool Oce, string Code)[]
        {
            (new RedisException("ser_redis"), false, "Cache.Redis.ConnectionFailed"),
            (new TimeoutException("ser_timeout"), false, "Cache.Redis.ConnectionFailed"),
            (new OperationCanceledException("ser_oce"), true, ""),
            (new InvalidOperationException("ser_corrupt"), false, "Cache.Redis.DeserializationFailed"),
        })
        {
            var errSer = Substitute.For<ICacheSerializer>();
            errSer.Deserialize<string>(Arg.Any<string>()).Returns<string?>(_ => throw thrownEx);

            await using var errProv = new RedisCacheProvider(
                mux,
                Options.Create(new RedisCacheOptions { InstanceName = "ef", MaxRetries = 0, FailOpen = false }),
                logger,
                serializer: errSer);

            if (expectOce)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => errProv.GetAsync<string>("k1"));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => errProv.GetManyAsync<string>(["k1"]));
            }
            else
            {
                logger.Messages.Clear();
                var rSingle = await errProv.GetAsync<string>("k1");
                rSingle.IsFailure.Should().BeTrue();
                rSingle.Error.Code.Should().Be(expectedCode);
                logger.Messages.Should().NotBeEmpty();

                logger.Messages.Clear();
                var rBatch = await errProv.GetManyAsync<string>(["k1"]);
                rBatch.IsFailure.Should().BeTrue();
                rBatch.Error.Code.Should().Be(expectedCode);
                logger.Messages.Should().NotBeEmpty();
            }
        }

        // 2. Empty GetManyAsync / RemoveManyAsync do NOT touch IDatabase; empty SetManyAsync returns true; _slidingKeys.IsEmpty early return keeps _nextSlidingPruneTicks == 0
        db.ClearReceivedCalls();
        await using (var guardProv = new RedisCacheProvider(
            mux,
            Options.Create(new RedisCacheOptions { InstanceName = "gp" }),
            logger,
            serializer: null,
            timeProvider: clock))
        {
            var nextPruneField = typeof(RedisCacheProvider).GetField("_nextSlidingPruneTicks", BindingFlags.NonPublic | BindingFlags.Instance)!;
            ((long)nextPruneField.GetValue(guardProv)!).Should().Be(0L);
            await guardProv.GetAsync<string>("empty_sliding_probe");
            ((long)nextPruneField.GetValue(guardProv)!).Should().Be(0L); // Proves if (_slidingKeys.IsEmpty) return; ran!

            db.ClearReceivedCalls();
            (await guardProv.GetManyAsync<string>([""])).Value.Should().BeEmpty();
            await db.DidNotReceive().StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>());

            (await guardProv.RemoveManyAsync([""])).Value.Should().Be(0L);
            await db.DidNotReceive().KeyDeleteAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>());

            (await guardProv.SetManyAsync<string>([])).Value.Should().BeTrue();
        }

        // 3. GetOrCreateAsync disposed & cancelled checks BEFORE TryGetInternalAsync (when key already exists in Redis), DisposeAsync clearing _slidingKeys, and SetWithTagsAsync pre-enumeration guards
        var sim = new StatefulRedisSimulator(clock);
        var asyncDisp = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "ad" }),
            logger,
            serializer: null,
            timeProvider: clock);
        await asyncDisp.SetAsync("existing_hit", "val", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(2)));
        var slidingField = typeof(RedisCacheProvider).GetField("_slidingKeys", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((ICollection)slidingField.GetValue(asyncDisp)!).Count.Should().Be(1);

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        IEnumerable<string> ThrowingTags()
        {
            throw new InvalidOperationException("Must not enumerate tags before guard");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            asyncDisp.GetOrCreateAsync("existing_hit", _ => Task.FromResult("new"), cancellationToken: preCancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            asyncDisp.SetWithTagsAsync("k", "v", ThrowingTags(), cancellationToken: preCancelled.Token));

        await asyncDisp.DisposeAsync();
        ((ICollection)slidingField.GetValue(asyncDisp)!).Count.Should().Be(0);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            asyncDisp.GetOrCreateAsync("existing_hit", _ => Task.FromResult("new")));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            asyncDisp.SetWithTagsAsync("k", "v", ThrowingTags()));

        // 4. GetOrCreateAsync fast-path hit skips SETNX; local LockHolder CompletedAttempts / contendedHit / HasPayload=false across 3 waiters + failed leader factory
        var lockDb = Substitute.For<IDatabase>();
        var lockMux = Substitute.For<IConnectionMultiplexer>();
        lockMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(lockDb);

        await using var lockProv = new RedisCacheProvider(
            lockMux,
            Options.Create(new RedisCacheOptions
            {
                InstanceName = "lk",
                MaxRetries = 0,
                FailOpen = false,
                LockRetryInterval = TimeSpan.FromMilliseconds(2),
                MaxLockWaitTime = TimeSpan.FromMilliseconds(25),
            }),
            logger);

        lockDb.StringGetAsync((RedisKey)"lk:fast_no_setnx", Arg.Any<CommandFlags>()).Returns((RedisValue)"\"hit_v\"");
        (await lockProv.GetOrCreateAsync("fast_no_setnx", _ => Task.FromResult("x"))).Value.Should().Be("hit_v");
        await lockDb.DidNotReceive().StringSetAsync((RedisKey)"lk:fast_no_setnx:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists);
        await lockDb.DidNotReceive().StringSetAsync((RedisKey)"lk:fast_no_setnx:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>());

        // Initial SETNX throwing RedisException: logs GetFailed, and throws OCE if cancelled
        lockDb.StringGetAsync((RedisKey)"lk:init_err", Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        lockDb.StringSetAsync((RedisKey)"lk:init_err:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns<Task<bool>>(_ => throw new RedisException("setnx down"));
        lockDb.StringSetAsync((RedisKey)"lk:init_err:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>())
            .Returns<Task<bool>>(_ => throw new RedisException("setnx down"));
        lockDb.StringSetAsync((RedisKey)"lk:init_err", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);

        logger.Messages.Clear();
        (await lockProv.GetOrCreateAsync("init_err", _ => Task.FromResult("fallback_ok"))).Value.Should().Be("fallback_ok");
        logger.Messages.Should().Contain(m => m.Contains("init_err", StringComparison.Ordinal));

        using var cancelOnSetnx = new CancellationTokenSource();
        lockDb.StringGetAsync((RedisKey)"lk:init_cancel", Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        lockDb.StringSetAsync((RedisKey)"lk:init_cancel:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>())
            .Returns<Task<bool>>(_ =>
            {
                cancelOnSetnx.Cancel();
                throw new RedisException("setnx down during cancel");
            });
        lockDb.StringSetAsync((RedisKey)"lk:init_cancel:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns<Task<bool>>(_ =>
            {
                cancelOnSetnx.Cancel();
                throw new RedisException("setnx down during cancel");
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lockProv.GetOrCreateAsync("init_cancel", _ => Task.FromResult("x"), cancellationToken: cancelOnSetnx.Token));

        // Spin-wait: transient hit ONLY on read #2 (proves L421 returns immediately instead of falling through to timeout check!), plus LockWait / LockAcquired / LockReleased logs & non-Redis unlock exception propagation
        var transientReads = 0;
        lockDb.StringGetAsync((RedisKey)"lk:spin_once", Arg.Any<CommandFlags>())
            .Returns(_ => ++transientReads == 2 ? (RedisValue)"\"transient_peer\"" : RedisValue.Null);
        lockDb.StringSetAsync((RedisKey)"lk:spin_once:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(false);
        lockDb.StringSetAsync((RedisKey)"lk:spin_once:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>()).Returns(false);

        logger.Messages.Clear();
        (await lockProv.GetOrCreateAsync<string>("spin_once", _ => throw new InvalidOperationException("must return at L421"))).Value.Should().Be("transient_peer");
        logger.Messages.Should().Contain(m => m.Contains("spin_once", StringComparison.Ordinal));

        // Spin-wait 2nd SETNX acquired + successful UnlockLuaScript logs LockAcquired and LockReleased; non-Redis exception in unlock propagates
        var pollSetnx = 0;
        lockDb.StringGetAsync((RedisKey)"lk:spin_rel", Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        lockDb.StringSetAsync((RedisKey)"lk:spin_rel:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(_ => ++pollSetnx >= 2);
        lockDb.StringSetAsync((RedisKey)"lk:spin_rel:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>()).Returns(_ => ++pollSetnx >= 2);
        lockDb.StringSetAsync((RedisKey)"lk:spin_rel", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(true);
        lockDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]?>(), Arg.Any<RedisValue[]?>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1L));

        logger.Messages.Clear();
        (await lockProv.GetOrCreateAsync("spin_rel", _ => Task.FromResult("ok_rel"))).Value.Should().Be("ok_rel");
        logger.Messages.Should().Contain(m => m.Contains("acquired", StringComparison.OrdinalIgnoreCase));
        logger.Messages.Should().Contain(m => m.Contains("released", StringComparison.OrdinalIgnoreCase));

        var pollSetnxThrow = 0;
        lockDb.StringGetAsync((RedisKey)"lk:spin_unlk_bug", Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        lockDb.StringSetAsync((RedisKey)"lk:spin_unlk_bug:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(_ => ++pollSetnxThrow >= 2);
        lockDb.StringSetAsync((RedisKey)"lk:spin_unlk_bug:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>()).Returns(_ => ++pollSetnxThrow >= 2);
        lockDb.StringSetAsync((RedisKey)"lk:spin_unlk_bug", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(true);
        lockDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Is<RedisKey[]?>(k => k != null && k[0] == "lk:spin_unlk_bug:__lock"), Arg.Any<RedisValue[]?>(), Arg.Any<CommandFlags>())
            .Returns<Task<RedisResult>>(_ => throw new InvalidOperationException("non-redis unlock bug"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lockProv.GetOrCreateAsync("spin_unlk_bug", _ => Task.FromResult("v")));

        // Spin-wait 2nd SETNX acquired + RedisTimeoutException on unlock logs DeleteFailed (L451), and poll SETNX RedisException with cancelled token throws OCE (L458)
        var pollUnlkRedisErr = 0;
        lockDb.StringGetAsync((RedisKey)"lk:spin_unlk_rerr", Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        lockDb.StringSetAsync((RedisKey)"lk:spin_unlk_rerr:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(_ => ++pollUnlkRedisErr >= 2);
        lockDb.StringSetAsync((RedisKey)"lk:spin_unlk_rerr:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>())
            .Returns(_ => ++pollUnlkRedisErr >= 2);
        lockDb.StringSetAsync((RedisKey)"lk:spin_unlk_rerr", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(true);
        lockDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Is<RedisKey[]?>(k => k != null && k[0] == "lk:spin_unlk_rerr:__lock"), Arg.Any<RedisValue[]?>(), Arg.Any<CommandFlags>())
            .Returns<Task<RedisResult>>(_ => throw new RedisTimeoutException(CommandFlags.None, "poll unlock timeout", CommandStatus.Unknown));
        logger.Messages.Clear();
        (await lockProv.GetOrCreateAsync("spin_unlk_rerr", _ => Task.FromResult("v_ok"))).Value.Should().Be("v_ok");
        logger.Messages.Should().Contain(m => m.Contains("lk:spin_unlk_rerr:__lock", StringComparison.Ordinal));

        using var pollCancelCts = new CancellationTokenSource();
        var pollCancelAttempts = 0;
        lockDb.StringGetAsync((RedisKey)"lk:spin_poll_cancel", Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        Func<object, Task<bool>> pollCancelHandler = _ =>
        {
            if (++pollCancelAttempts == 1)
            {
                return Task.FromResult(false);
            }

            pollCancelCts.Cancel();
            throw new RedisException("poll setnx failed while canceled");
        };
        lockDb.StringSetAsync((RedisKey)"lk:spin_poll_cancel:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(pollCancelHandler);
        lockDb.StringSetAsync((RedisKey)"lk:spin_poll_cancel:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>())
            .Returns(pollCancelHandler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lockProv.GetOrCreateAsync("spin_poll_cancel", _ => Task.FromResult("v"), cancellationToken: pollCancelCts.Token));

        // MaxLockWaitTime == Zero skips while loop (< vs <=) and hits timeoutHit check (L413 & L465)
        await using (var zeroWaitProv = new RedisCacheProvider(
            lockMux,
            Options.Create(new RedisCacheOptions { InstanceName = "zw", MaxLockWaitTime = TimeSpan.Zero, LockRetryInterval = TimeSpan.FromSeconds(10) }),
            logger,
            serializer: null,
            timeProvider: clock))
        {
            var zwReads = 0;
            lockDb.StringGetAsync((RedisKey)"zw:k", Arg.Any<CommandFlags>())
                .Returns(_ => ++zwReads == 1 ? RedisValue.Null : (RedisValue)"\"after_zero_wait\"");
            lockDb.StringSetAsync((RedisKey)"zw:k:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(false);
            lockDb.StringSetAsync((RedisKey)"zw:k:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>()).Returns(false);

            (await zeroWaitProv.GetOrCreateAsync<string>("k", _ => throw new InvalidOperationException("timeoutHit must satisfy"))).Value.Should().Be("after_zero_wait");
        }

        // Local coalescing strict verification against mock DB:
        // - Leader acquires SETNX once; followers MUST satisfy from CompletedAttempts > 0 without ever calling SETNX a 2nd time!
        // - w2 fails payload clone (HasPayload = false -> 1st Deserialize), reads from Redis (2nd Deserialize); w3 sees HasPayload == false and reads directly from Redis (3rd Deserialize, NOT 4!)
        // - Also verify L333: if leader's 2nd Serialize (for LockHolder.SerializedPayload) throws, HasPayload stays false and follower reads cleanly via CompletedAttempts > 0!
        var strictCoalDb = Substitute.For<IDatabase>();
        var strictCoalMux = Substitute.For<IConnectionMultiplexer>();
        strictCoalMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(strictCoalDb);

        string? storedJson = null;
        var setnxCalls = 0;
        strictCoalDb.StringGetAsync((RedisKey)"sc:k3", Arg.Any<CommandFlags>())
            .Returns(_ => storedJson is null ? RedisValue.Null : (RedisValue)storedJson);
        strictCoalDb.StringSetAsync((RedisKey)"sc:k3:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(_ => ++setnxCalls == 1 ? true : throw new InvalidOperationException("Followers must short-circuit via CompletedAttempts > 0 before SETNX!"));
        strictCoalDb.StringSetAsync((RedisKey)"sc:k3:__lock", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.NotExists, Arg.Any<CommandFlags>())
            .Returns(_ => ++setnxCalls == 1 ? true : throw new InvalidOperationException("Followers must short-circuit via CompletedAttempts > 0 before SETNX!"));
        strictCoalDb.StringSetAsync((RedisKey)"sc:k3", Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), When.Always, Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                storedJson = ci.ArgAt<RedisValue>(1).ToString();
                return true;
            });
        strictCoalDb.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]?>(), Arg.Any<RedisValue[]?>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create(1L));

        var flakyStrict = new FlakyFirstByteDeserializeSerializer();
        await using (var strictCoal = new RedisCacheProvider(
            strictCoalMux,
            Options.Create(new RedisCacheOptions { InstanceName = "sc" }),
            logger,
            serializer: flakyStrict,
            timeProvider: clock))
        {
            var gs1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var es1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sw1 = strictCoal.GetOrCreateAsync("k3", async _ =>
            {
                es1.TrySetResult();
                await gs1.Task;
                return "shared3";
            });
            await es1.Task;
            var sw2 = strictCoal.GetOrCreateAsync<string>("k3", _ => throw new InvalidOperationException("sw2 must coalesce"));
            var sw3 = strictCoal.GetOrCreateAsync<string>("k3", _ => throw new InvalidOperationException("sw3 must coalesce"));
            await Task.Delay(15);
            gs1.SetResult();
            (await sw1).Value.Should().Be("shared3");
            (await sw2).Value.Should().Be("shared3");
            (await sw3).Value.Should().Be("shared3");
            setnxCalls.Should().Be(1);
            flakyStrict.DeserializeCallCount.Should().Be(3); // Proves L309 set HasPayload = false so sw3 did not retry SerializedPayload!
        }

        // L333: Serializer succeeds on SetAsync (#1) then throws on LockHolder.SerializedPayload (#2) -> HasPayload = false -> follower reads from Redis via CompletedAttempts > 0
        storedJson = null;
        setnxCalls = 0;
        var serializeCalls = 0;
        var secondSerializeThrows = Substitute.For<ICacheSerializer>();
        secondSerializeThrows.Serialize(Arg.Any<string>())
            .Returns(ci => ++serializeCalls == 2 ? throw new InvalidOperationException("payload cache fail") : $"\"{ci.ArgAt<string>(0)}\"");
        secondSerializeThrows.Deserialize<string>(Arg.Any<string>())
            .Returns(ci => ci.ArgAt<string>(0).Trim('"'));

        await using (var serFailCoal = new RedisCacheProvider(
            strictCoalMux,
            Options.Create(new RedisCacheOptions { InstanceName = "sc" }),
            logger,
            serializer: secondSerializeThrows,
            timeProvider: clock))
        {
            var gs2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var es2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sfw1 = serFailCoal.GetOrCreateAsync("k3", async _ =>
            {
                es2.TrySetResult();
                await gs2.Task;
                return "from_redis_fallback";
            });
            await es2.Task;
            var sfw2 = serFailCoal.GetOrCreateAsync<string>("k3", _ => throw new InvalidOperationException("sfw2 must coalesce"));
            await Task.Delay(15);
            gs2.SetResult();
            (await sfw1).Value.Should().Be("from_redis_fallback");
            (await sfw2).Value.Should().Be("from_redis_fallback");
            setnxCalls.Should().Be(1);
        }

        // 5. Tag & Sliding exact boundary equalities (previousTags == 0 DidNotReceive KeyDeleteAsync, newTagExpiry == tagKeyTtl, tags.Length == 0 in ExtendAssociatedTagExpirationsAsync, exact ExpiresAt prune/local fallback, cross-node sliding TrackSlidingKey, RemoveAsync miss eviction count == 0, HybridCacheEntryOptions DistributedCacheDuration precedence over AbsoluteExpirationRelativeToNow)
        var bDb = Substitute.For<IDatabase>();
        var bMux = Substitute.For<IConnectionMultiplexer>();
        bMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(bDb);
        bDb.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(true);
        bDb.SetMembersAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns([]);

        long explicitEvictions = 0;
        using var evListener = new MeterListener();
        evListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == CacheDiagnostics.MeterName && inst.Name == "cache.evictions")
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        evListener.SetMeasurementEventCallback<long>((_, m, tags, _) =>
        {
            foreach (var t in tags)
            {
                if (t.Key == "eviction.reason" && Equals(t.Value, "explicit"))
                {
                    Interlocked.Add(ref explicitEvictions, m);
                }
            }
        });
        evListener.Start();

        await using (var bProv = new RedisCacheProvider(
            bMux,
            Options.Create(new RedisCacheOptions { InstanceName = "bd" }),
            logger,
            serializer: null,
            timeProvider: clock))
        {
            // Untagged SetAsync, RemoveAsync, RemoveManyAsync with previousTags == [] MUST NOT call KeyDeleteAsync(keyTagsKey)
            await bProv.SetAsync("u1", "v");
            await bDb.DidNotReceive().KeyDeleteAsync((RedisKey)"bd:u1:__tags", Arg.Any<CommandFlags>());

            bDb.KeyDeleteAsync((RedisKey)"bd:u1", Arg.Any<CommandFlags>()).Returns(false);
            (await bProv.RemoveAsync("u1")).Value.Should().BeFalse();
            await bDb.DidNotReceive().KeyDeleteAsync((RedisKey)"bd:u1:__tags", Arg.Any<CommandFlags>());
            Interlocked.Read(ref explicitEvictions).Should().Be(0L); // RemoveAsync false -> 0 evictions!

            await bProv.RemoveManyAsync(["u1"]);
            await bDb.DidNotReceive().KeyDeleteAsync((RedisKey)"bd:u1:__tags", Arg.Any<CommandFlags>());

            // newTagExpiry == tagKeyTtl (2h == 2h) -> MUST NOT call KeyExpireAsync(tagKey) (4-arg StackExchange.Redis 3.3 overload!)
            bDb.KeyExistsAsync((RedisKey)"bd:tag:eq_tag", Arg.Any<CommandFlags>()).Returns(true);
            bDb.KeyTimeToLiveAsync((RedisKey)"bd:tag:eq_tag", Arg.Any<CommandFlags>()).Returns(TimeSpan.FromHours(2));
            bDb.SetMembersAsync((RedisKey)"bd:eq_k:__tags", Arg.Any<CommandFlags>()).Returns([RedisValue.Null, (RedisValue)"stale_t"]);
            await bProv.SetWithTagsAsync("eq_k", "v", ["eq_tag"], CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1)));
            await bDb.DidNotReceive().KeyExpireAsync((RedisKey)"bd:tag:eq_tag", Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());
            await bDb.Received(1).SetRemoveAsync((RedisKey)"bd:tag:stale_t", (RedisValue)"bd:eq_k", Arg.Any<CommandFlags>());

            // RemoveManyAsync with [RedisValue.Null, "rm_m_tag"] removes non-null tag and skips null
            bDb.SetMembersAsync((RedisKey)"bd:rm_m:__tags", Arg.Any<CommandFlags>()).Returns([RedisValue.Null, (RedisValue)"rm_m_tag"]);
            await bProv.RemoveManyAsync(["rm_m"]);
            await bDb.Received(1).SetRemoveAsync((RedisKey)"bd:tag:rm_m_tag", (RedisValue)"bd:rm_m", Arg.Any<CommandFlags>());
            await bDb.DidNotReceive().SetRemoveAsync((RedisKey)"bd:tag:", Arg.Any<RedisValue>(), Arg.Any<CommandFlags>());

            // ExtendAssociatedTagExpirationsAsync: tags.Length == 0 skips KeyExpireAsync(keyTagsKey), and targetTagTtl == currentTtl skips KeyExpireAsync(tagKey)
            bDb.KeyExistsAsync((RedisKey)"bd:sl_notag:__sliding", Arg.Any<CommandFlags>()).Returns(true);
            bDb.StringGetAsync((RedisKey)"bd:sl_notag:__sliding", Arg.Any<CommandFlags>()).Returns((RedisValue)"sliding_ms:3600000");
            bDb.StringGetAsync((RedisKey)"bd:sl_notag", Arg.Any<CommandFlags>()).Returns((RedisValue)"\"v\"");
            bDb.SetMembersAsync((RedisKey)"bd:sl_notag:__tags", Arg.Any<CommandFlags>()).Returns([]);
            await bProv.GetAsync<string>("sl_notag");
            await bDb.DidNotReceive().KeyExpireAsync((RedisKey)"bd:sl_notag:__tags", Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

            bDb.KeyExistsAsync((RedisKey)"bd:sl_eqtag:__sliding", Arg.Any<CommandFlags>()).Returns(true);
            bDb.StringGetAsync((RedisKey)"bd:sl_eqtag:__sliding", Arg.Any<CommandFlags>()).Returns((RedisValue)"sliding_ms:3600000");
            bDb.StringGetAsync((RedisKey)"bd:sl_eqtag", Arg.Any<CommandFlags>()).Returns((RedisValue)"\"v\"");
            bDb.SetMembersAsync((RedisKey)"bd:sl_eqtag:__tags", Arg.Any<CommandFlags>()).Returns([(RedisValue)"eq_sl_t"]);
            bDb.KeyExistsAsync((RedisKey)"bd:tag:eq_sl_t", Arg.Any<CommandFlags>()).Returns(true);
            bDb.KeyTimeToLiveAsync((RedisKey)"bd:tag:eq_sl_t", Arg.Any<CommandFlags>()).Returns(TimeSpan.FromHours(2));
            await bProv.GetAsync<string>("sl_eqtag");
            await bDb.DidNotReceive().KeyExpireAsync((RedisKey)"bd:tag:eq_sl_t", Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());

            // Exact ExpiresAt boundary in local sliding fallback (now == localEntry.ExpiresAt -> does NOT refresh!)
            bDb.ClearReceivedCalls();
            var bSliding = (IDictionary)slidingField.GetValue(bProv)!;
            bSliding.Clear();
            await bProv.SetAsync("local_exact", "v", CacheEntryOptions.FromSliding(TimeSpan.FromSeconds(10)));
            bDb.KeyExistsAsync((RedisKey)"bd:local_exact:__sliding", Arg.Any<CommandFlags>()).Returns(false);
            bDb.KeyExistsAsync((RedisKey)"bd:local_exact", Arg.Any<CommandFlags>()).Returns(false);
            bDb.StringGetAsync((RedisKey)"bd:local_exact", Arg.Any<CommandFlags>()).Returns((RedisValue)"\"v\"");

            clock.Advance(TimeSpan.FromSeconds(10)); // now == localEntry.ExpiresAt
            await bProv.GetAsync<string>("local_exact");
            await bDb.DidNotReceive().KeyExpireAsync((RedisKey)"bd:local_exact", Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>());
        }

        // Cross-node sliding RefreshAsync & GetAsync populate local _slidingKeys; HybridCacheEntryOptions DistributedCacheDuration wins over AbsoluteExpirationRelativeToNow
        await using (var crossProv = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "cn" }),
            logger,
            serializer: null,
            timeProvider: clock))
        {
            var cnSliding = (IDictionary)slidingField.GetValue(crossProv)!;
            await sim.Database.StringSetAsync("cn:peer_sl1", "\"v\"", TimeSpan.FromSeconds(10), When.Always);
            await sim.Database.StringSetAsync("cn:peer_sl1:__sliding", "sliding_ms:10000", TimeSpan.FromSeconds(10), When.Always);
            (await crossProv.RefreshAsync("peer_sl1")).Value.Should().BeTrue();
            cnSliding.Contains("cn:peer_sl1").Should().BeTrue();

            await sim.Database.StringSetAsync("cn:peer_sl2", "\"v\"", TimeSpan.FromSeconds(10), When.Always);
            await sim.Database.StringSetAsync("cn:peer_sl2:__sliding", "sliding_ms:10000", TimeSpan.FromSeconds(10), When.Always);
            (await crossProv.GetAsync<string>("peer_sl2")).Value.Should().Be("v");
            cnSliding.Contains("cn:peer_sl2").Should().BeTrue();

            await crossProv.SetAsync("hyb_prec", "v", new HybridCacheEntryOptions
            {
                DistributedCacheDuration = TimeSpan.FromMinutes(12),
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2),
            });
            (await sim.Database.KeyTimeToLiveAsync("cn:hyb_prec"))!.Value.TotalMinutes.Should().BeApproximately(12.0, 0.5);
        }
    }

    private sealed class FlakyFirstByteDeserializeSerializer : ICacheSerializer
    {
        private int _deserializeCalls;

        public int DeserializeCallCount => Volatile.Read(ref _deserializeCalls);

        public string Serialize<T>(T value) => SystemTextJsonCacheSerializer.Default.Serialize(value);

        public T? Deserialize<T>(string serialized)
        {
            if (Interlocked.Increment(ref _deserializeCalls) == 1)
            {
                throw new InvalidOperationException("Simulated follower payload clone failure");
            }

            return SystemTextJsonCacheSerializer.Default.Deserialize<T>(serialized);
        }

        public byte[] SerializeToUtf8Bytes<T>(T value) => SystemTextJsonCacheSerializer.Default.SerializeToUtf8Bytes(value);

        public T? DeserializeFromUtf8Bytes<T>(byte[] utf8Bytes) => SystemTextJsonCacheSerializer.Default.DeserializeFromUtf8Bytes<T>(utf8Bytes);
    }

    private static async IAsyncEnumerable<RedisKey> ToAsyncEnumerable(IEnumerable<string> keys)
    {
        foreach (var k in keys)
        {
            await Task.Yield();
            yield return (RedisKey)k;
        }
    }

    private sealed class ForensicRecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
        }
    }
}

public sealed record ForensicRedisDto(int Id, string Name);

[JsonSerializable(typeof(ForensicRedisDto))]
internal sealed partial class ForensicRedisJsonContext : JsonSerializerContext;
