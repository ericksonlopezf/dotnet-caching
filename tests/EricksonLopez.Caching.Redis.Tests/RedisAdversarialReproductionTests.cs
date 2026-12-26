// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Result;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

/// <summary>
/// Reproduction test suite proving Redis provider defects found during audit.
/// </summary>
public sealed class RedisAdversarialReproductionTests
{
    private readonly IConnectionMultiplexer _multiplexer = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly RedisCacheOptions _options = new()
    {
        InstanceName = "repro_app",
        Database = 0,
        MaxRetries = 2,
        RetryDelay = TimeSpan.FromMilliseconds(5)
    };

    private RedisCacheProvider CreateProvider()
    {
        _multiplexer.GetDatabase(_options.Database).Returns(_database);
        return new RedisCacheProvider(
            _multiplexer,
            Options.Create(_options),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default);
    }

    [Fact]
    public async Task Defect_RedisTimeoutException_IsNowHandledGracefully_ReturnsFailureResult()
    {
        // RedisTimeoutException inherits from System.TimeoutException, NOT RedisException!
        typeof(RedisTimeoutException).IsSubclassOf(typeof(RedisException)).Should().BeFalse(
            "PROOF OF TYPE HIERARCHY: RedisTimeoutException inherits from TimeoutException, NOT RedisException");

        var provider = CreateProvider();
        _database.StringGetAsync(Arg.Any<RedisKey>())
            .ThrowsAsync(new RedisTimeoutException(CommandFlags.None, "Timeout performing GET (5000ms)", CommandStatus.WaitingToBeSent));

        // VERIFIED REMEDIATION: calling GetAsync now catches TimeoutException and returns Failure result instead of crashing
        var result = await provider.GetAsync<string>("timeout_key");
        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Cache.Redis.ConnectionFailed");
        result.Error.Description.Should().Contain("Timeout performing GET");
    }

    [Fact]
    public async Task Defect_SlidingExpiration_NowSlidesOnGetAsync_InRedis()
    {
        // VERIFIED REMEDIATION (DEF-03): Sliding expiration refreshed on read
        var provider = CreateProvider();
        var slidingTtl = TimeSpan.FromMinutes(10);

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);
        _database.StringGetAsync(Arg.Is<RedisKey>(k => k.ToString() == "repro_app:sliding_key"))
            .Returns((RedisValue)"\"data\"");

        // Configure item with sliding expiration
        await provider.SetAsync("sliding_key", "data", new CacheEntryOptions { SlidingExpiration = slidingTtl });

        // Read item with sliding expiration
        var result = await provider.GetAsync<string>("sliding_key");
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be("data");

        // VERIFIED REMEDIATION: KeyExpireAsync IS now called on read, refreshing TTL!
        await _database.Received(1).KeyExpireAsync(
            Arg.Is<RedisKey>(k => k.ToString() == "repro_app:sliding_key"),
            slidingTtl);
    }

    [Fact]
    public async Task Defect_DEF02_SetWithTagsAsync_DoesNotMutateCallerOptions()
    {
        // Arrange
        var provider = CreateProvider();
        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);

        var originalOptions = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
            Tags = ["initial_tag"]
        };

        // Act
        var result = await provider.SetWithTagsAsync("item:1", "value", ["new_tag_1", "new_tag_2"], originalOptions);

        // Assert - VERIFIED REMEDIATION (DEF-02): originalOptions.Tags is untouched!
        result.IsSuccess.Should().BeTrue();
        originalOptions.Tags.Should().NotBeNull();
        originalOptions.Tags!.Should().ContainSingle().Which.Should().Be("initial_tag");
    }

    [Theory]
    [InlineData("key:__lock")]
    [InlineData("order:123:__lock")]
    [InlineData("catalog:item:__tags")]
    [InlineData("session:user:__sliding")]
    public async Task Defect_DEF05_ReservedSuffixKeyInjection_ThrowsArgumentException(string maliciousKey)
    {
        // Arrange
        var provider = CreateProvider();

        // Act & Assert - VERIFIED REMEDIATION (DEF-05): Keys with internal reserved suffixes are rejected immediately
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetAsync<string>(maliciousKey));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.SetAsync(maliciousKey, "data"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RemoveAsync(maliciousKey));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.ExistsAsync(maliciousKey));
    }

    [Fact]
    public async Task Defect_DEF06_LockTimeout_SingleFlightFallback_PreventsConcurrentStampede()
    {
        // Arrange
        var fastLockOptions = new RedisCacheOptions
        {
            InstanceName = "repro_app",
            Database = 0,
            MaxRetries = 2,
            RetryDelay = TimeSpan.FromMilliseconds(5),
            MaxLockWaitTime = TimeSpan.FromMilliseconds(40),
            LockRetryInterval = TimeSpan.FromMilliseconds(10)
        };
        _multiplexer.GetDatabase(fastLockOptions.Database).Returns(_database);

        var provider = new RedisCacheProvider(
            _multiplexer,
            Options.Create(fastLockOptions),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default);

        const string key = "stampede_timeout_key";

        string? storedValue = null;
        _database.StringSetAsync(
            Arg.Is<RedisKey>(k => k.ToString() == "repro_app:stampede_timeout_key"),
            Arg.Any<RedisValue>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<bool>(),
            Arg.Any<When>(),
            Arg.Any<CommandFlags>())
            .Returns(callInfo =>
            {
                storedValue = callInfo.ArgAt<RedisValue>(1).ToString();
                return true;
            });

        _database.StringGetAsync(Arg.Is<RedisKey>(k => k.ToString() == "repro_app:stampede_timeout_key"))
            .Returns(_ => storedValue != null ? (RedisValue)storedValue : RedisValue.Null);

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), When.NotExists)
            .Returns(false); // Lock acquisition fails across cluster

        var factoryExecutions = 0;

        // Act: 10 concurrent requests arrive at the same time and exhaust lock wait timeout
        var tasks = new Task<Result<string>>[10];
        for (var i = 0; i < 10; i++)
        {
            tasks[i] = provider.GetOrCreateAsync(key, _ =>
            {
                System.Threading.Interlocked.Increment(ref factoryExecutions);
                return Task.FromResult("single_flight_computed_value");
            });
        }

        var results = await Task.WhenAll(tasks);

        // Assert - VERIFIED REMEDIATION (DEF-06): All requests succeed with fallback value, but factory only runs once locally
        foreach (var res in results)
        {
            res.IsSuccess.Should().BeTrue();
            res.Value.Should().Be("single_flight_computed_value");
        }
        factoryExecutions.Should().Be(1, "Local single-flight lock ensures factory is executed at most once despite cluster lock timeout");
    }

    [Fact]
    public async Task Defect_DEF08_TagSetTtlClobbering_DoesNotTruncateLongerTtl()
    {
        // Arrange
        var provider = CreateProvider();
        const string tag = "long_lived_category";
        var existingTagTtl = TimeSpan.FromDays(7);
        var shortLivedKeyExpiry = TimeSpan.FromMinutes(2);

        _database.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(true);

        // Existing tag has 7 days TTL
        _database.KeyTimeToLiveAsync(Arg.Is<RedisKey>(k => k.ToString() == "repro_app:tag:long_lived_category"))
            .Returns(existingTagTtl);

        var shortOptions = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = shortLivedKeyExpiry,
            Tags = [tag]
        };

        // Act: set a 2-minute key associated with the 7-day tag
        var result = await provider.SetAsync("short_key", "payload", shortOptions);

        // Assert - VERIFIED REMEDIATION (DEF-08): KeyExpireAsync was NOT called on tagKey to truncate 7 days down to 1 hour!
        result.IsSuccess.Should().BeTrue();
        await _database.DidNotReceive().KeyExpireAsync(
            Arg.Is<RedisKey>(k => k.ToString() == "repro_app:tag:long_lived_category"),
            Arg.Is<TimeSpan?>(t => t.HasValue && t.Value < existingTagTtl));
    }

    [Fact]
    public async Task Defect_DEF09_RemoveByPrefixAsync_ReturnsSuccessTrueOnZeroMatches()
    {
        // Arrange
        var provider = CreateProvider();
        _database.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(RedisResult.Create((RedisValue)0L));

        // Act
        var result = await provider.RemoveByPrefixAsync("nonexistent:prefix:");

        // Assert - VERIFIED REMEDIATION (DEF-09): Contract requires true on 0 keys removed
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeTrue("ICacheProvider specification dictates returning true when 0 keys match prefix");
    }

    [Fact]
    public async Task Defect_DEF10_VirtualTimeProvider_RoutesDelaysThroughInjectedTimeProvider()
    {
        // Arrange
        var fakeTime = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var singleRetryOptions = new RedisCacheOptions
        {
            InstanceName = "repro_app",
            Database = 0,
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromSeconds(5)
        };

        _multiplexer.GetDatabase(singleRetryOptions.Database).Returns(_database);

        var provider = new RedisCacheProvider(
            _multiplexer,
            Options.Create(singleRetryOptions),
            NullLogger<RedisCacheProvider>.Instance,
            SystemTextJsonCacheSerializer.Default,
            fakeTime);

        _database.StringGetAsync(Arg.Any<RedisKey>())
            .ThrowsAsync(new RedisException("transient network hiccup"));

        // Act: Start GetAsync which encounters a retry loop
        var getTask = provider.GetAsync<string>("retry_key");

        // The task is awaiting virtual time
        getTask.IsCompleted.Should().BeFalse();

        // Advance fake time beyond retry delay
        fakeTime.Advance(TimeSpan.FromSeconds(10));

        var result = await getTask;

        // Assert - VERIFIED REMEDIATION (DEF-10): The delay completed via virtual time advancement
        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Cache.Redis.ConnectionFailed");
    }
}
