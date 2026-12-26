// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Result;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

/// <summary>
/// Multi-node distributed Redis simulation, adversarial security/memory/concurrency regressions,
/// and Section 30 Cross-Provider Contract Parity suite across Memory, Redis, Hybrid, and TenantPartitioned providers.
/// </summary>
public sealed class RedisMultiNodeAndContractTests
{
    private static RedisCacheProvider CreateSimulatedNode(
        StatefulRedisSimulator simulator,
        TimeProvider timeProvider,
        string instanceName = "cluster_app",
        TimeSpan? defaultAbsoluteExpiration = null)
    {
        var options = new RedisCacheOptions
        {
            InstanceName = instanceName,
            Database = 0,
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromMilliseconds(5),
            LockTimeout = TimeSpan.FromSeconds(5),
            LockRetryInterval = TimeSpan.FromMilliseconds(10),
            MaxLockWaitTime = TimeSpan.FromMilliseconds(50),
            DefaultAbsoluteExpiration = defaultAbsoluteExpiration ?? TimeSpan.FromMinutes(30)
        };

        return new RedisCacheProvider(
            simulator.Multiplexer,
            Options.Create(options),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default,
            timeProvider);
    }

    [Fact]
    public async Task MultiNode_SlidingExpiration_NodeASets_NodeBReadsAndRefreshesTtlAcrossCluster()
    {
        var clock = new FakeTimeProvider();
        var redis = new StatefulRedisSimulator(clock);
        using var nodeA = CreateSimulatedNode(redis, clock);
        using var nodeB = CreateSimulatedNode(redis, clock);

        var sliding = TimeSpan.FromMinutes(10);
        await nodeA.SetAsync("session:distributed", "token_xyz", CacheEntryOptions.FromSliding(sliding));

        // Advance 6 minutes (< 10 min): Node B (cold local _slidingKeys!) reads key
        clock.Advance(TimeSpan.FromMinutes(6));
        var readByB = await nodeB.GetAsync<string>("session:distributed");
        readByB.IsSuccess.Should().BeTrue();
        readByB.Value.Should().Be("token_xyz");

        // Advance another 6 minutes (12 min total since Node A write, > 10 min initial TTL!)
        // Must still be alive because Node B refreshed BOTH data key and :__sliding companion key!
        clock.Advance(TimeSpan.FromMinutes(6));
        var readByA = await nodeA.GetAsync<string>("session:distributed");
        readByA.IsSuccess.Should().BeTrue();
        readByA.Value.Should().Be("token_xyz", "Node B read at t=6m must extend sliding expiration to t=16m across cluster");

        // Advance 11 minutes with no reads -> must expire naturally
        clock.Advance(TimeSpan.FromMinutes(11));
        var expiredRead = await nodeB.GetAsync<string>("session:distributed");
        expiredRead.IsSuccess.Should().BeTrue();
        expiredRead.Value.Should().BeNull();
    }

    [Fact]
    public async Task MultiNode_RefreshAsync_And_GetManyAsync_RespectSlidingExpiration()
    {
        var clock = new FakeTimeProvider();
        var redis = new StatefulRedisSimulator(clock);
        // DefaultAbsoluteExpiration = 2 minutes, SlidingExpiration = 20 minutes!
        // Bug before fix: RefreshAsync overwrote 20-minute sliding key TTL down to 2-minute DefaultAbsoluteExpiration!
        using var nodeA = CreateSimulatedNode(redis, clock, defaultAbsoluteExpiration: TimeSpan.FromMinutes(2));
        using var nodeB = CreateSimulatedNode(redis, clock, defaultAbsoluteExpiration: TimeSpan.FromMinutes(2));

        await nodeA.SetAsync("slide:1", "v1", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(20)));
        await nodeA.SetAsync("slide:2", "v2", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(20)));

        clock.Advance(TimeSpan.FromMinutes(15));

        // Node B calls RefreshAsync on slide:1 and GetManyAsync on slide:2
        var refreshRes = await nodeB.RefreshAsync("slide:1");
        refreshRes.IsSuccess.Should().BeTrue();
        refreshRes.Value.Should().BeTrue();

        var batchRes = await nodeB.GetManyAsync<string>(["slide:2"]);
        batchRes.IsSuccess.Should().BeTrue();
        batchRes.Value.Should().ContainKey("slide:2");

        // Advance 10 minutes (total 25m > initial 20m, and 10m > DefaultAbsoluteExpiration of 2m!)
        clock.Advance(TimeSpan.FromMinutes(10));

        (await nodeA.GetAsync<string>("slide:1")).Value.Should().Be("v1", "RefreshAsync must use entry sliding window, not DefaultAbsoluteExpiration");
        (await nodeA.GetAsync<string>("slide:2")).Value.Should().Be("v2", "GetManyAsync must refresh sliding TTL on hits");
    }

    [Fact]
    public async Task SlidingKeys_HighCardinalityAndNaturalExpiration_StrictlyBoundedAndPruned()
    {
        var clock = new FakeTimeProvider();
        var redis = new StatefulRedisSimulator(clock);
        using var node = CreateSimulatedNode(redis, clock);

        // Insert 5,500 sliding keys (exceeding MaxSlidingMetadataEntries = 4,096)
        for (var i = 0; i < 5_500; i++)
        {
            await node.SetAsync($"high_card_{i}", "payload", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(5)));
        }

        var slidingField = typeof(RedisCacheProvider).GetField("_slidingKeys", BindingFlags.NonPublic | BindingFlags.Instance);
        var slidingDict = (IDictionary)slidingField!.GetValue(node)!;

        slidingDict.Count.Should().BeLessThanOrEqualTo(4096, "In-memory sliding metadata cache must be strictly bounded");

        // Let all entries expire naturally in Redis without calling RemoveAsync
        clock.Advance(TimeSpan.FromMinutes(10));

        // Trigger a single read/write operation -> expired local metadata must be pruned
        await node.GetAsync<string>("any_probe_key");
        slidingDict.Count.Should().Be(0, "Naturally expired sliding metadata must be pruned to prevent unbounded memory leak");
    }

    [Fact]
    public async Task TagPrefixKeyCollision_Attack_RejectedWithArgumentException_PreventingWrongTypeCrash()
    {
        var clock = new FakeTimeProvider();
        var redis = new StatefulRedisSimulator(clock);
        using var node = CreateSimulatedNode(redis, clock);

        await node.SetWithTagsAsync("product:100", "MacBook", ["featured"]);

        // Attacker attempts to write a STRING key named "tag:featured" which collides with BuildTagKey("featured") SET!
        await Assert.ThrowsAsync<ArgumentException>(() => node.SetAsync("tag:featured", "malicious_overwrite"));
        await Assert.ThrowsAsync<ArgumentException>(() => node.GetAsync<string>("tag:featured"));
        await Assert.ThrowsAsync<ArgumentException>(() => node.RemoveAsync("tag:featured"));

        // Verify tag set remains intact and RemoveByTagAsync succeeds without WRONGTYPE crash
        var evictRes = await node.RemoveByTagAsync("featured");
        evictRes.IsSuccess.Should().BeTrue();
        evictRes.Value.Should().BeTrue();
        (await node.GetAsync<string>("product:100")).Value.Should().BeNull();
    }

    [Fact]
    public async Task PrefixAndTagDeletionLuaScripts_PreserveActiveLocksAndTagSets_WhileCleaningCompanionKeys()
    {
        var clock = new FakeTimeProvider();
        var redis = new StatefulRedisSimulator(clock);
        using var node = CreateSimulatedNode(redis, clock, instanceName: "app");

        // Create tagged + sliding user entries under prefix "t" / "tenantA:"
        var opts = new CacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(10),
            Tags = ["promo"]
        };
        await node.SetAsync("tenantA:item1", "v1", opts);
        await node.SetAsync("tenantA:item2", "v2", opts);

        // Simulate an active distributed lock under "tenantA:inflight:__lock"
        await redis.Database.StringSetAsync("app:tenantA:inflight:__lock", "active_lock_token", TimeSpan.FromSeconds(30), When.NotExists);

        redis.RawKeyExists("app:tenantA:item1:__sliding").Should().BeTrue();
        redis.RawKeyExists("app:tenantA:item1:__tags").Should().BeTrue();
        redis.RawKeyExists("app:tag:promo").Should().BeTrue();

        // Act 1: RemoveByPrefixAsync("t") matches "app:t*" -> BOTH "app:tenantA:*" AND "app:tag:promo" AND "app:tenantA:inflight:__lock"!
        var prefixRes = await node.RemoveByPrefixAsync("t");
        prefixRes.IsSuccess.Should().BeTrue();

        // Active distributed lock MUST NOT be deleted!
        redis.RawKeyExists("app:tenantA:inflight:__lock").Should().BeTrue("PrefixDeletionLuaScript must never delete active :__lock keys");
        // Tag index SET "app:tag:promo" MUST NOT be corrupted/deleted by string prefix scan!
        redis.RawKeyExists("app:tag:promo").Should().BeTrue("PrefixDeletionLuaScript must only unlink string cache entries, not tag SETs");
        // Companion :__sliding and :__tags keys for deleted items MUST be cleaned!
        redis.RawKeyExists("app:tenantA:item1:__sliding").Should().BeFalse();
        redis.RawKeyExists("app:tenantA:item1:__tags").Should().BeFalse();

        // Act 2: Verify RemoveManyAsync and RemoveByTagAsync also clean :__sliding and :__tags companion keys
        await node.SetAsync("bulk:1", "b1", opts);
        await node.SetAsync("tagged:1", "t1", opts);

        await node.RemoveManyAsync(["bulk:1"]);
        redis.RawKeyExists("app:bulk:1:__sliding").Should().BeFalse("RemoveManyAsync must delete :__sliding companion key");

        await node.RemoveByTagAsync("promo");
        redis.RawKeyExists("app:tagged:1:__sliding").Should().BeFalse("TagDeletionLuaScript must delete :__sliding companion key");
        redis.RawKeyExists("app:tagged:1:__tags").Should().BeFalse("TagDeletionLuaScript must delete :__tags companion key");
    }

    [Fact]
    public async Task LockTimeoutFallback_IncompatibleGenericTypes_And_ConcurrentDisposal_DoNotThrowInvalidCastOrObjectDisposed()
    {
        var mux = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        var opts = new RedisCacheOptions
        {
            InstanceName = "race_app",
            LockRetryInterval = TimeSpan.FromMilliseconds(5),
            MaxLockWaitTime = TimeSpan.FromMilliseconds(15)
        };
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        // Force distributed lock timeout so callers enter local _localLocks fallback
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists).Returns(false);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(RedisValue.Null);
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>()).Returns(true);

        var provider = new RedisCacheProvider(mux, Options.Create(opts), NullLogger<RedisCacheProvider>.Instance);

        using var barrier = new ManualResetEventSlim(false);
        var stringTask = Task.Run(() => provider.GetOrCreateAsync<string>("shared_polymorphic_key", async ct =>
        {
            barrier.Set();
            await Task.Delay(30, ct);
            return "not_an_integer";
        }));

        barrier.Wait(TimeSpan.FromSeconds(2));
        var intTask = Task.Run(() => provider.GetOrCreateAsync<int>("shared_polymorphic_key", _ => Task.FromResult(42)));

        var strRes = await stringTask;
        var intRes = await intTask;

        strRes.IsSuccess.Should().BeTrue();
        strRes.Value.Should().Be("not_an_integer");
        intRes.IsSuccess.Should().BeTrue();
        intRes.Value.Should().Be(42);

        // Now verify concurrent Dispose while another GetOrCreateAsync is mid-flight in _localLocks
        using var disposeGate = new ManualResetEventSlim(false);
        var inflightTask = Task.Run(() => provider.GetOrCreateAsync<string>("dispose_race_key", async ct =>
        {
            disposeGate.Set();
            await Task.Delay(30, ct);
            return "completed_before_release";
        }));

        disposeGate.Wait(TimeSpan.FromSeconds(2));
        await provider.DisposeAsync();

        var inflightRes = await inflightTask;
        inflightRes.IsSuccess.Should().BeTrue();
        inflightRes.Value.Should().Be("completed_before_release");
    }

    [Fact]
    public async Task ExpireAsync_TimeSpanMaxValue_ReturnsInvalidTimeToLiveFailure()
    {
        var clock = new FakeTimeProvider();
        var redis = new StatefulRedisSimulator(clock);
        using var node = CreateSimulatedNode(redis, clock);

        await node.SetAsync("ttl_key", "val");
        var res = await node.ExpireAsync("ttl_key", TimeSpan.MaxValue);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Cache.InvalidTimeToLive");
    }

    public static TheoryData<string> AllProviderKinds => new()
    {
        "Memory",
        "Redis",
        "Hybrid",
        "TenantMemory",
        "TenantRedis"
    };

    [Theory]
    [MemberData(nameof(AllProviderKinds))]
    public async Task Section30_ProviderContractParity_IdenticalSemanticsAcrossAllProviders(string providerKind)
    {
        var clock = new FakeTimeProvider();
        var redisSim = new StatefulRedisSimulator(clock);
        using var memory = new MemoryCacheProvider(clock);
        using var redis = CreateSimulatedNode(redisSim, clock, instanceName: "parity");

        ITaggedCacheProvider sut = providerKind switch
        {
            "Memory" => memory,
            "Redis" => redis,
            "Hybrid" => new HybridCacheProvider(new MemoryCacheProvider(clock), redis, failOpenOnRemoval: false),
            "TenantMemory" => new TenantPartitionedCacheProvider(memory, () => "tenant:alpha"),
            "TenantRedis" => new TenantPartitionedCacheProvider(redis, () => "tenant:alpha"),
            _ => throw new ArgumentOutOfRangeException(nameof(providerKind))
        };

        // 1. Miss semantics
        var miss = await sut.GetAsync<string>("missing");
        miss.IsSuccess.Should().BeTrue();
        miss.Value.Should().BeNull();
        (await sut.ExistsAsync("missing")).Value.Should().BeFalse();

        // 2. Set / Get / Overwrite semantics
        (await sut.SetAsync("user:1", "Alice")).Value.Should().BeTrue();
        (await sut.ExistsAsync("user:1")).Value.Should().BeTrue();
        (await sut.GetAsync<string>("user:1")).Value.Should().Be("Alice");

        (await sut.SetAsync("user:1", "Bob")).Value.Should().BeTrue();
        (await sut.GetAsync<string>("user:1")).Value.Should().Be("Bob");

        // 3. GetOrCreate single-flight semantics
        var factoryCalls = 0;
        var goc1 = await sut.GetOrCreateAsync("computed:1", _ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult(99);
        });
        var goc2 = await sut.GetOrCreateAsync("computed:1", _ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult(100);
        });
        goc1.Value.Should().Be(99);
        goc2.Value.Should().Be(99);
        factoryCalls.Should().Be(1);

        // 4. Bulk SetMany / GetMany / RemoveMany semantics (including empty key filtering)
        await sut.SetManyAsync([
            new KeyValuePair<string, string>("b:1", "one"),
            new KeyValuePair<string, string>("b:2", "two")
        ]);
        var many = await sut.GetManyAsync<string>(["b:1", "", "b:2", "b:missing"]);
        many.IsSuccess.Should().BeTrue();
        many.Value.Should().HaveCount(2);
        many.Value["b:1"].Should().Be("one");
        many.Value["b:2"].Should().Be("two");

        var removedCount = await sut.RemoveManyAsync(["b:1", "", "b:missing"]);
        removedCount.IsSuccess.Should().BeTrue();
        removedCount.Value.Should().Be(1);
        (await sut.ExistsAsync("b:1")).Value.Should().BeFalse();
        (await sut.ExistsAsync("b:2")).Value.Should().BeTrue();

        // 5. Tag invalidation & whitespace tag filtering
        await sut.SetWithTagsAsync("tagged:item", "secret", ["groupA", "   ", ""]);
        (await sut.RemoveByTagsAsync(["   ", "groupA"])).IsSuccess.Should().BeTrue();
        (await sut.GetAsync<string>("tagged:item")).Value.Should().BeNull();

        // 6. Prefix invalidation (including 0-match returning Success(true))
        await sut.SetAsync("pref:a", "1");
        await sut.SetAsync("pref:b", "2");
        (await sut.RemoveByPrefixAsync("pref:")).Value.Should().BeTrue();
        (await sut.GetAsync<string>("pref:a")).Value.Should().BeNull();
        (await sut.RemoveByPrefixAsync("nonexistent_pref:")).Value.Should().BeTrue();

        // 7. ExpireAsync boundary validation (<= 0 and TimeSpan.MaxValue)
        await sut.SetAsync("exp:1", "temp");
        (await sut.ExpireAsync("exp:1", TimeSpan.Zero)).Error.Code.Should().Be("Cache.InvalidTimeToLive");
        (await sut.ExpireAsync("exp:1", TimeSpan.FromSeconds(-5))).Error.Code.Should().Be("Cache.InvalidTimeToLive");
        (await sut.ExpireAsync("exp:1", TimeSpan.MaxValue)).Error.Code.Should().Be("Cache.InvalidTimeToLive");
        (await sut.ExpireAsync("exp:1", TimeSpan.FromMinutes(1))).Value.Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(2));
        (await sut.GetAsync<string>("exp:1")).Value.Should().BeNull();
    }
}
