// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Concurrent;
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
/// Empirical adversarial challenger suite verifying Redis defect remediations
/// DEF-03, DEF-05, DEF-06, DEF-08, DEF-09, DEF-10.
/// </summary>
public sealed class ChallengerRedisAdversarialTests
{
    private readonly IConnectionMultiplexer _multiplexer = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly FakeTimeProvider _fakeTimeProvider = new();

    private static RedisCacheOptions CreateDefaultOptions() => new()
    {
        InstanceName = "challenger_app",
        Database = 0,
        MaxRetries = 2,
        RetryDelay = TimeSpan.FromMilliseconds(5),
        LockTimeout = TimeSpan.FromSeconds(2),
        LockRetryInterval = TimeSpan.FromMilliseconds(10),
        MaxLockWaitTime = TimeSpan.FromMilliseconds(50),
        DefaultAbsoluteExpiration = TimeSpan.FromMinutes(30)
    };

    private RedisCacheProvider CreateProvider(RedisCacheOptions? options = null, TimeProvider? timeProvider = null)
    {
        var opt = options ?? CreateDefaultOptions();
        _multiplexer.GetDatabase(opt.Database).Returns(_database);
        return new RedisCacheProvider(
            _multiplexer,
            Options.Create(opt),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default,
            timeProvider ?? TimeProvider.System);
    }

    #region DEF-05: Reserved Suffix Key Injection Red Team Tests

    [Theory]
    [InlineData("user:session:__lock")]
    [InlineData("user:session:__tags")]
    [InlineData("user:session:__sliding")]
    [InlineData(":__lock")]
    [InlineData(":__tags")]
    [InlineData(":__sliding")]
    [InlineData("payload:data:__lock:__tags")]
    [InlineData("evil:__tags:__lock")]
    public async Task DEF05_ReservedSuffixKeyInjection_AllEntrypointsRejectWithArgumentException(string maliciousKey)
    {
        // Arrange
        var provider = CreateProvider();

        // Act & Assert across all key-accepting methods:
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetAsync<string>(maliciousKey));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetOrCreateAsync(maliciousKey, _ => Task.FromResult("val")));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.SetAsync(maliciousKey, "val"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.SetWithTagsAsync(maliciousKey, "val", ["tag1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RemoveAsync(maliciousKey));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.ExistsAsync(maliciousKey));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.ExpireAsync(maliciousKey, TimeSpan.FromMinutes(5)));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RefreshAsync(maliciousKey));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetManyAsync<string>([maliciousKey, "valid_key"]));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RemoveManyAsync([maliciousKey, "valid_key"]));
    }

    [Theory]
    [InlineData("legit_key_containing__lock__in_middle")]
    [InlineData("user:__lock:profile")]
    [InlineData("user:__tags:metadata")]
    [InlineData("user:__sliding:config")]
    [InlineData("__lock")] // Not starting with colon, not ending with :__lock
    [InlineData("__tags")]
    [InlineData("__sliding")]
    public async Task DEF05_LegitimateKeysContainingSubstrings_AreNotFalsePositives(string legitimateKey)
    {
        // Arrange
        var provider = CreateProvider();
        _database.StringGetAsync(Arg.Any<RedisKey>()).Returns((RedisValue)"\"safe_val\"");
        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);

        // Act: Should execute without throwing ArgumentException
        var getRes = await provider.GetAsync<string>(legitimateKey);
        var setRes = await provider.SetAsync(legitimateKey, "safe_val");

        // Assert
        getRes.IsSuccess.Should().BeTrue();
        setRes.IsSuccess.Should().BeTrue();
    }

    #endregion

    #region DEF-06: Concurrency & Lock Timeout Stampede Coalescing

    [Fact]
    public async Task DEF06_LockTimeoutStampede_128ConcurrentThreads_CoalesceToSingleFactoryExecution()
    {
        // Arrange
        var provider = CreateProvider();
        const string key = "stampede_heavy_key";
        var factoryExecutions = 0;

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(false); // Distributed lock always fails (timeout simulation)

        string? publishedValue = null;
        _database.StringSetAsync(
            Arg.Is<RedisKey>(k => k.ToString() == "challenger_app:stampede_heavy_key"),
            Arg.Any<RedisValue>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<bool>(),
            Arg.Any<When>(),
            Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                publishedValue = ci.ArgAt<RedisValue>(1).ToString();
                return true;
            });

        _database.StringGetAsync(Arg.Is<RedisKey>(k => k.ToString() == "challenger_app:stampede_heavy_key"))
            .Returns(_ => publishedValue != null ? (RedisValue)publishedValue : RedisValue.Null);

        // Act: Launch 128 concurrent requests on the same key
        const int concurrentCallers = 128;
        var tasks = new Task<Result<string>>[concurrentCallers];

        for (var i = 0; i < concurrentCallers; i++)
        {
            tasks[i] = Task.Run(() => provider.GetOrCreateAsync(key, async ct =>
            {
                Interlocked.Increment(ref factoryExecutions);
                await Task.Delay(10, ct); // simulate non-trivial computation
                return "coalesced_result";
            }));
        }

        var results = await Task.WhenAll(tasks);

        // Assert: EMPIRICAL PROOF - All 128 callers succeed and factory executed EXACTLY 1 time
        foreach (var res in results)
        {
            res.IsSuccess.Should().BeTrue();
            res.Value.Should().Be("coalesced_result");
        }

        factoryExecutions.Should().Be(1,
            "DEF-06 Remediation: Local single-flight lock must coalesce all 128 callers to exactly 1 factory execution");
    }

    [Fact]
    public async Task DEF06_LockTimeout_FactoryFailure_ReleasesLocalLockWithoutPermanentBlock()
    {
        // Arrange
        var provider = CreateProvider();
        const string key = "flaky_factory_key";

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(false); // Lock acquisition fails
        _database.StringGetAsync(Arg.Any<RedisKey>()).Returns(RedisValue.Null);

        // Act 1: First caller's factory throws an exception
        var firstResult = await provider.GetOrCreateAsync<string>(key, _ => throw new InvalidOperationException("External service down"));
        firstResult.IsFailure.Should().BeTrue();

        // Act 2: Second caller arrives after failure. It MUST NOT be permanently locked or blocked!
        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);

        var secondResult = await provider.GetOrCreateAsync(key, _ => Task.FromResult("recovered_value"));

        // Assert
        secondResult.IsSuccess.Should().BeTrue();
        secondResult.Value.Should().Be("recovered_value",
            "Subsequent caller must not be deadlocked by prior failed factory execution");
    }

    #endregion

    #region DEF-08: Tag Set TTL Clobbering Verification

    [Fact]
    public async Task DEF08_TagSetTtlClobbering_WhenKeyTtlIsLonger_ExtendsTagTtl()
    {
        // Arrange
        var provider = CreateProvider();
        const string tag = "growing_tag";
        var existingTagTtl = TimeSpan.FromHours(2);
        var longKeyExpiry = TimeSpan.FromDays(30);

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);
        _database.KeyTimeToLiveAsync(Arg.Is<RedisKey>(k => k.ToString() == "challenger_app:tag:growing_tag"))
            .Returns(existingTagTtl);

        var longOptions = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = longKeyExpiry,
            Tags = [tag]
        };

        // Act: Set long-lived key
        var result = await provider.SetAsync("long_key", "data", longOptions);
        result.IsSuccess.Should().BeTrue();

        // Assert: Tag TTL is extended because 30 days + 1 hour > 2 hours
        await _database.Received(1).KeyExpireAsync(
            Arg.Is<RedisKey>(k => k.ToString() == "challenger_app:tag:growing_tag"),
            longKeyExpiry.Add(TimeSpan.FromHours(1)));
    }

    #endregion

    #region DEF-09: Prefix Removal Contract Parity

    [Fact]
    public async Task DEF09_RemoveByPrefixAsync_ZeroMatchedKeys_ReturnsSuccessTrue()
    {
        // Arrange
        var provider = CreateProvider();
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create((RedisValue)0L));

        // Act
        var result = await provider.RemoveByPrefixAsync("nonexistent_prefix");

        // Assert
        result.IsSuccess.Should().BeTrue("DEF-09 Remediation: Contract requires Success(true) even when 0 keys match");
        result.Value.Should().BeTrue();
    }

    #endregion

    #region DEF-10: TimeProvider Virtual Delays

    [Fact]
    public async Task DEF10_LockRetryLoop_UsesInjectedTimeProvider()
    {
        // Arrange
        var fastLockOptions = CreateDefaultOptions();
        fastLockOptions.MaxLockWaitTime = TimeSpan.FromMilliseconds(30);
        fastLockOptions.LockRetryInterval = TimeSpan.FromMilliseconds(10);

        var timeProvider = new FakeTimeProvider();
        var provider = CreateProvider(fastLockOptions, timeProvider);

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(false); // Lock acquisition fails
        _database.StringGetAsync(Arg.Any<RedisKey>()).Returns(RedisValue.Null);
        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);

        // Act: Start GetOrCreateAsync task
        var task = provider.GetOrCreateAsync("spin_key", _ => Task.FromResult("spin_computed"));

        // Advance virtual time through the spin-wait interval
        timeProvider.Advance(TimeSpan.FromMilliseconds(50));

        var result = await task;

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be("spin_computed");
    }

    #endregion

    #region DEF-03: Sliding Expiration Forensic Analysis

    [Fact]
    public async Task DEF03_SlidingExpiration_LocalNodeRefreshesTtl_OnGetAsync()
    {
        // Arrange
        var provider = CreateProvider();
        var sliding = TimeSpan.FromMinutes(15);

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);
        _database.StringGetAsync(Arg.Is<RedisKey>(k => k.ToString() == "challenger_app:sliding_item"))
            .Returns((RedisValue)"\"active_data\"");

        await provider.SetAsync("sliding_item", "active_data", new CacheEntryOptions { SlidingExpiration = sliding });

        // Act: Local node reads item
        var result = await provider.GetAsync<string>("sliding_item");

        // Assert: KeyExpireAsync is called with sliding duration
        result.IsSuccess.Should().BeTrue();
        await _database.Received(1).KeyExpireAsync(
            Arg.Is<RedisKey>(k => k.ToString() == "challenger_app:sliding_item"),
            sliding);
    }

    [Fact]
    public async Task DEF03_SlidingKeys_ExpiredKeysPrunedAutomaticallyOnSubsequentOperations()
    {
        // Arrange: Node creates provider and sets 100 sliding keys
        var provider = CreateProvider(timeProvider: _fakeTimeProvider);
        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);
        _database.StringGetAsync(Arg.Any<RedisKey>()).Returns(RedisValue.Null);

        const int count = 100;
        for (var i = 0; i < count; i++)
        {
            await provider.SetAsync($"sliding_key_{i}", $"val_{i}", new CacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(5) });
        }

        var slidingField = typeof(RedisCacheProvider).GetField("_slidingKeys", BindingFlags.NonPublic | BindingFlags.Instance);
        var slidingDict = slidingField!.GetValue(provider) as IDictionary;
        slidingDict.Should().NotBeNull();
        slidingDict!.Count.Should().Be(count);

        // Simulation: All 100 keys expire naturally in Redis over time (NO explicit provider.RemoveAsync call)
        _fakeTimeProvider.Advance(TimeSpan.FromHours(1));

        // Subsequent operation triggers TTL-aware pruning of expired sliding metadata
        await provider.GetAsync<string>("probe_key");

        slidingDict.Count.Should().Be(0,
            "DEF-03 Remediation: TTL-aware sliding metadata cache must prune naturally expired entries to prevent unbounded memory growth");
    }

    #endregion
}
