// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

[Collection("SequentialRedisTelemetry")]
public sealed class ReviewerRedisAdversarialRegressionTests
{
    private static RedisCacheProvider CreateNode(
        StatefulRedisSimulator simulator,
        FakeTimeProvider clock,
        string instanceName = "rev_app",
        TimeSpan? defaultAbsoluteExpiration = null)
    {
        var opts = new RedisCacheOptions
        {
            InstanceName = instanceName,
            DefaultAbsoluteExpiration = defaultAbsoluteExpiration ?? TimeSpan.FromMinutes(5),
            LockTimeout = TimeSpan.FromSeconds(5),
            LockRetryInterval = TimeSpan.FromMilliseconds(10),
            MaxLockWaitTime = TimeSpan.FromMilliseconds(150),
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromMilliseconds(5)
        };

        return new RedisCacheProvider(
            simulator.Multiplexer,
            Options.Create(opts),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default,
            clock);
    }

    [Fact]
    public async Task GetManyAsync_WhenCachedValueIsNull_IncludesNullKeyInReturnedDictionary()
    {
        var clock = new FakeTimeProvider();
        var sim = new StatefulRedisSimulator(clock);
        using var node = CreateNode(sim, clock);

        await node.SetAsync<string?>("null_key", null);
        await node.SetAsync<string?>("present_key", "hello");

        var batch = await node.GetManyAsync<string?>(["null_key", "present_key", "missing_key"]);

        batch.IsSuccess.Should().BeTrue();
        batch.Value.Should().HaveCount(2);
        batch.Value.Should().ContainKey("null_key").WhoseValue.Should().BeNull();
        batch.Value.Should().ContainKey("present_key").WhoseValue.Should().Be("hello");
        batch.Value.Should().NotContainKey("missing_key");
    }

    [Fact]
    public async Task SetManyAsync_WhenBatchContainsReservedInvalidKey_PreValidatesWithoutPartialWrites()
    {
        var clock = new FakeTimeProvider();
        var sim = new StatefulRedisSimulator(clock);
        using var node = CreateNode(sim, clock);

        var items = new Dictionary<string, string>
        {
            ["valid:first"] = "should_not_commit",
            ["tag:poison"] = "evil"
        };

        var act = () => node.SetManyAsync(items);
        await act.Should().ThrowAsync<ArgumentException>();

        var exists = await node.ExistsAsync("valid:first");
        exists.Value.Should().BeFalse("SetManyAsync must validate all keys before mutating Redis");
    }

    [Fact]
    public async Task RefreshAsync_WithCombinedAbsoluteAndSlidingExpiration_EnforcesSlidingWindowAndAbsoluteCeiling()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var sim = new StatefulRedisSimulator(clock);
        using var node = CreateNode(sim, clock);

        // Case 1: 10m absolute + 2m sliding -> idle for 3m must expire at 2m!
        await node.SetAsync("idle_combo", "secret", new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
            SlidingExpiration = TimeSpan.FromMinutes(2)
        });

        clock.Advance(TimeSpan.FromMinutes(3));
        (await node.GetAsync<string>("idle_combo")).Value.Should().BeNull();

        // Case 2: 5m absolute + 2m sliding -> read every 90s must still expire at hard 5m ceiling!
        await node.SetAsync("active_combo", "token", new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
            SlidingExpiration = TimeSpan.FromMinutes(2)
        });

        for (var step = 0; step < 3; step++)
        {
            clock.Advance(TimeSpan.FromSeconds(90)); // 1.5m, 3.0m, 4.5m
            var read = await node.GetAsync<string>("active_combo");
            read.Value.Should().Be("token");
        }

        // At 4.5m, remaining absolute lifetime is only 30s (NOT 2m!). Advancing 45s (to 5m15s) must expire it.
        clock.Advance(TimeSpan.FromSeconds(45));
        (await node.GetAsync<string>("active_combo")).Value.Should().BeNull();
    }

    [Fact]
    public async Task MultiNodeSlidingOverwrite_AndExpireAsync_DoNotResurrectStaleSlidingWindow()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var sim = new StatefulRedisSimulator(clock);
        using var nodeA = CreateNode(sim, clock);
        using var nodeB = CreateNode(sim, clock);

        // Node A caches with 10m sliding
        await nodeA.SetAsync("shared_cfg", "v1", new CacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(10)
        });

        // Node B overwrites with non-sliding 30s absolute TTL
        await nodeB.SetAsync("shared_cfg", "v2_short", new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30)
        });

        // Node A reads "shared_cfg" — must NOT clobber 30s TTL back to 10m via stale _slidingKeys!
        var readOnA = await nodeA.GetAsync<string>("shared_cfg");
        readOnA.Value.Should().Be("v2_short");

        clock.Advance(TimeSpan.FromSeconds(40));
        (await nodeA.GetAsync<string>("shared_cfg")).Value.Should().BeNull();

        // Same for ExpireAsync: explicit ExpireAsync(20s) on a sliding key must clear sliding renewal
        await nodeA.SetAsync("explicit_exp", "v1", new CacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(10)
        });
        await nodeA.ExpireAsync("explicit_exp", TimeSpan.FromSeconds(20));
        (await nodeA.GetAsync<string>("explicit_exp")).Value.Should().Be("v1");

        clock.Advance(TimeSpan.FromSeconds(25));
        (await nodeA.GetAsync<string>("explicit_exp")).Value.Should().BeNull();
    }

    [Fact]
    public async Task RemoveByTagAndRemoveByPrefix_CleanSiblingTagSets_PreventingPhantomEvictionOfSubsequentUntaggedWrites()
    {
        var clock = new FakeTimeProvider();
        var sim = new StatefulRedisSimulator(clock);
        using var node = CreateNode(sim, clock);

        // 1. Tag eviction cleans sibling tag sets
        await node.SetWithTagsAsync("order:100", "tagged_v1", ["tag_alpha", "tag_beta"]);
        await node.RemoveByTagAsync("tag_alpha");

        // Rewrite same key WITHOUT tags
        await node.SetAsync("order:100", "untagged_v2");

        // Evicting tag_beta must NOT delete untagged_v2!
        await node.RemoveByTagAsync("tag_beta");
        (await node.GetAsync<string>("order:100")).Value.Should().Be("untagged_v2");

        // 2. Prefix eviction cleans tag sets
        await node.SetWithTagsAsync("invoice:200", "tagged_inv_v1", ["tag_gamma"]);
        await node.RemoveByPrefixAsync("invoice:");

        await node.SetAsync("invoice:200", "untagged_inv_v2");
        await node.RemoveByTagAsync("tag_gamma");
        (await node.GetAsync<string>("invoice:200")).Value.Should().Be("untagged_inv_v2");
    }

    [Theory]
    [InlineData("TAG:promo")]
    [InlineData("Tag:Mixed")]
    [InlineData("user:1:__LOCK")]
    [InlineData("user:1:__TAGS")]
    [InlineData("user:1:__SLIDING")]
    public async Task ValidateKey_CaseInsensitiveReservedPrefixesAndSuffixes_ThrowsArgumentException(string reservedKey)
    {
        var clock = new FakeTimeProvider();
        var sim = new StatefulRedisSimulator(clock);
        using var node = CreateNode(sim, clock);

        await Assert.ThrowsAsync<ArgumentException>(() => node.GetAsync<string>(reservedKey));
        await Assert.ThrowsAsync<ArgumentException>(() => node.SetAsync(reservedKey, "x"));
    }

    [Fact]
    public async Task SetWithTagsAsync_WithOptionsTagsAndUntimedTagSet_UnionsTagsAndProtectsTtl()
    {
        var clock = new FakeTimeProvider();
        var sim = new StatefulRedisSimulator(clock);
        using var node = CreateNode(sim, clock);

        // 1. SetWithTagsAsync unions options.Tags + tags parameter
        var opts = new CacheEntryOptions { Tags = ["opt_tag"] };
        await node.SetWithTagsAsync("sku:1", "Widget", ["param_tag"], opts);
        opts.Tags.Should().Equal(["opt_tag"]);

        await node.RemoveByTagAsync("opt_tag");
        (await node.ExistsAsync("sku:1")).Value.Should().BeFalse();

        // 2. Pre-existing immortal tag set (PTTL == -1 / null) must NOT be given a finite expiry
        await sim.Database.SetAddAsync("rev_app:tag:immortal", "rev_app:permanent_entry");
        (await sim.Database.KeyTimeToLiveAsync("rev_app:tag:immortal")).Should().BeNull();

        await node.SetWithTagsAsync("short_lived", "temp", ["immortal"], new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1)
        });

        // Advance 3 hours: short_lived expires, but the pre-existing untimed tag set must remain alive!
        clock.Advance(TimeSpan.FromHours(3));
        (await sim.Database.KeyExistsAsync("rev_app:tag:immortal")).Should().BeTrue();
    }

    [Fact]
    public async Task GetOrCreateAsync_WhenRedisIsDown_CoalescesConcurrentLocalCallersIntoSingleFactoryExecution()
    {
        var mux = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        var opts = new RedisCacheOptions
        {
            InstanceName = "outage_app",
            MaxRetries = 0,
            RetryDelay = TimeSpan.FromMilliseconds(1)
        };
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        var connEx = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "Cluster down", null, CommandStatus.Unknown);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .ThrowsAsync(connEx);
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>())
            .ThrowsAsync(connEx);
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .ThrowsAsync(connEx);

        await using var provider = new RedisCacheProvider(mux, Options.Create(opts), NullLogger<RedisCacheProvider>.Instance);

        var factoryCalls = 0;
        var tasks = new Task<EricksonLopez.Result.Result<string>>[32];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(() => provider.GetOrCreateAsync("critical_db_query", async ct =>
            {
                Interlocked.Increment(ref factoryCalls);
                await Task.Delay(40, ct);
                return "coalesced_fallback";
            }));
        }

        var results = await Task.WhenAll(tasks);
        results.Should().OnlyContain(r => r.IsSuccess && r.Value == "coalesced_fallback");
        factoryCalls.Should().Be(1, "local single-flight lock must prevent a 32x DB stampede during a Redis outage");
    }

    [Fact]
    public void RedisCacheOptions_InvalidProperties_ThrowEagerly()
    {
        var opts = new RedisCacheOptions();

        Assert.Throws<ArgumentException>(() => opts.Configuration = "");
        Assert.Throws<ArgumentException>(() => opts.Configuration = "   ");
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.Database = -2);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.MaxRetries = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.RetryDelay = TimeSpan.FromMilliseconds(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.DefaultAbsoluteExpiration = TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.DefaultAbsoluteExpiration = TimeSpan.FromDays(3651));
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.LockTimeout = TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.LockRetryInterval = TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.LockRetryInterval = Timeout.InfiniteTimeSpan);
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.MaxLockWaitTime = TimeSpan.FromMilliseconds(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.MaxLockWaitTime = TimeSpan.FromDays(3651));
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.RetryDelay = TimeSpan.FromDays(3651));
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.LockTimeout = TimeSpan.FromDays(3651));
        Assert.Throws<ArgumentOutOfRangeException>(() => opts.LockRetryInterval = TimeSpan.FromDays(3651));

        // Exact valid boundary values
        opts.Database = -1;
        opts.Database.Should().Be(-1);
        opts.MaxRetries = 0;
        opts.MaxRetries.Should().Be(0);
        opts.RetryDelay = TimeSpan.Zero;
        opts.RetryDelay.Should().Be(TimeSpan.Zero);
        opts.MaxLockWaitTime = TimeSpan.Zero;
        opts.MaxLockWaitTime.Should().Be(TimeSpan.Zero);
        opts.DefaultAbsoluteExpiration = CacheEntryOptions.MaxAllowedDuration;
        opts.DefaultAbsoluteExpiration.Should().Be(CacheEntryOptions.MaxAllowedDuration);
    }

    [Fact]
    public async Task RedisServiceCollectionExtensions_AllOverloads_ValidateArgumentsAndConfigureServices()
    {
        Microsoft.Extensions.DependencyInjection.IServiceCollection? nullServices = null;
        var mux = Substitute.For<IConnectionMultiplexer>();

        Assert.Throws<ArgumentNullException>(() => nullServices!.AddRedisCaching(_ => { }));
        Assert.Throws<ArgumentNullException>(() => new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddRedisCaching((Action<RedisCacheOptions>)null!));
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddRedisCaching(mux));
        Assert.Throws<ArgumentNullException>(() => new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddRedisCaching((IConnectionMultiplexer)null!));
        Assert.Throws<ArgumentNullException>(() => nullServices!.AddRedisCaching(_ => mux));
        Assert.Throws<ArgumentNullException>(() => new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddRedisCaching((Func<IServiceProvider, IConnectionMultiplexer>)null!));

        // Factory overload with configure delegate vs null configure delegate
        var s1 = new ServiceCollection();
        s1.AddSingleton<ILogger<RedisCacheProvider>>(NullLogger<RedisCacheProvider>.Instance);
        s1.AddRedisCaching(_ => mux, o => o.InstanceName = "factory_configured");
        await using (var sp1 = s1.BuildServiceProvider())
        {
            sp1.GetRequiredService<IOptions<RedisCacheOptions>>().Value.InstanceName.Should().Be("factory_configured");
            sp1.GetRequiredService<ICacheSerializer>().Should().BeSameAs(SystemTextJsonCacheSerializer.Default);
            sp1.GetRequiredService<ICacheProvider>().Should().BeSameAs(sp1.GetRequiredService<ITaggedCacheProvider>());
        }

        // Externally supplied multiplexer MUST NOT be disposed when RedisCacheProvider is disposed
        mux.DidNotReceive().Dispose();

        var s2 = new ServiceCollection();
        s2.AddSingleton<ILogger<RedisCacheProvider>>(NullLogger<RedisCacheProvider>.Instance);
        var customSerializer = Substitute.For<ICacheSerializer>();
        s2.AddSingleton(customSerializer);
        s2.AddRedisCaching(_ => mux, configure: null);
        await using (var sp2 = s2.BuildServiceProvider())
        {
            sp2.GetRequiredService<ICacheSerializer>().Should().BeSameAs(customSerializer);
            sp2.GetRequiredService<IOptions<RedisCacheOptions>>().Value.Configuration.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public async Task RedisCacheProvider_PreCancelledTokens_SerializerPrecedence_AndTelemetrySpans()
    {
        var clock = new FakeTimeProvider();
        var sim = new StatefulRedisSimulator(clock);

        var optionsSerializer = Substitute.For<ICacheSerializer>();
        optionsSerializer.Serialize(Arg.Any<string>()).Returns("\"from_options_serializer\"");
        optionsSerializer.Deserialize<string>(Arg.Any<string>()).Returns("deserialized_from_options");

        var opts = new RedisCacheOptions
        {
            InstanceName = "span_probe",
            Serializer = optionsSerializer
        };

        using var providerWithOptionsSerializer = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(opts),
            NullLogger<RedisCacheProvider>.Instance,
            serializer: null,
            timeProvider: clock);

        await providerWithOptionsSerializer.SetAsync("ser_k", "raw");
        (await providerWithOptionsSerializer.GetAsync<string>("ser_k")).Value.Should().Be("deserialized_from_options");

        // Pre-cancelled token across all Redis methods must throw OperationCanceledException immediately
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ct = cts.Token;

        using var node = CreateNode(sim, clock, "cancel_probe");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.GetAsync<string>("k", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.GetOrCreateAsync("k", _ => Task.FromResult("v"), cancellationToken: ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.SetAsync("k", "v", cancellationToken: ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.SetWithTagsAsync("k", "v", ["t"], cancellationToken: ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.RemoveAsync("k", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.RemoveByPrefixAsync("p", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.ExistsAsync("k", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.GetManyAsync<string>(["k"], ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.SetManyAsync([new KeyValuePair<string, string>("k", "v")], cancellationToken: ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.RemoveManyAsync(["k"], ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.ExpireAsync("k", TimeSpan.FromMinutes(1), ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.RefreshAsync("k", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.RemoveByTagAsync("t", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => node.RemoveByTagsAsync(["t"], ct));

        // Capture Activity spans for every Redis operation
        var capturedOps = new System.Collections.Concurrent.ConcurrentBag<(string DisplayName, string? Op, string? Key)>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = src => src.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = act =>
            {
                if (Equals(act.GetTagItem("cache.provider"), "redis"))
                {
                    capturedOps.Add((act.DisplayName, act.GetTagItem("cache.operation")?.ToString(), act.GetTagItem("cache.key")?.ToString()));
                }
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        using var tracedNode = CreateNode(sim, clock, "trace_probe");
        await tracedNode.SetAsync("tk1", "v1");
        await tracedNode.GetAsync<string>("tk1");
        await tracedNode.ExistsAsync("tk1");
        await tracedNode.GetOrCreateAsync("tk2", _ => Task.FromResult("v2"));
        await tracedNode.SetWithTagsAsync("tk3", "v3", ["ttag1"]);
        await tracedNode.GetManyAsync<string>(["tk1"]);
        await tracedNode.SetManyAsync([new KeyValuePair<string, string>("tk4", "v4")]);
        await tracedNode.ExpireAsync("tk1", TimeSpan.FromMinutes(2));
        await tracedNode.RefreshAsync("tk1");
        await tracedNode.RemoveAsync("tk4");
        await tracedNode.RemoveManyAsync(["tk2"]);
        await tracedNode.RemoveByPrefixAsync("tk1");
        await tracedNode.RemoveByTagAsync("ttag1");
        await tracedNode.RemoveByTagsAsync(["ttag2"]);

        capturedOps.Select(x => x.Op).Should().Contain([
            "set", "get", "exists", "get_or_create", "set_with_tags",
            "get_many", "set_many", "expire", "refresh", "remove",
            "remove_many", "remove_by_prefix", "remove_by_tag", "remove_by_tags"
        ]);
    }
}
