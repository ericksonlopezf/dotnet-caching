// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

[Collection("SequentialRedisTelemetry")]
public sealed class RedisTelemetryAndBoundaryMutationTests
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

    private sealed class ThrowingCacheSerializer : ICacheSerializer
    {
        public string Serialize<T>(T value) => throw new InvalidOperationException("Serializer fault");
        public T? Deserialize<T>(string value) => throw new InvalidOperationException("Deserializer fault");
        public byte[] SerializeToUtf8Bytes<T>(T value) => throw new InvalidOperationException("Serializer fault");
        public T? DeserializeFromUtf8Bytes<T>(byte[] bytes) => throw new InvalidOperationException("Deserializer fault");
    }

    [Fact]
    public async Task RedisCacheProvider_AllOperationsAndFailureModes_EmitExactSpansAndMetrics()
    {
        using var capture = new TelemetryCapture();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var sim = new StatefulRedisSimulator(clock);

        await using var provider = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "rtel", MaxRetries = 0 }),
            NullLogger<RedisCacheProvider>.Instance,
            serializer: null,
            timeProvider: clock);

        // 1. GetAsync Miss -> SetAsync -> GetAsync Hit -> GetOrCreateAsync Hit
        (await provider.GetAsync<string>("k1")).Value.Should().BeNull();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "redis" && m.Operation == "GetAsync");

        await provider.SetAsync("k1", "val1");
        capture.Clear();
        (await provider.GetAsync<string>("k1")).Value.Should().Be("val1");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "redis" && m.Operation == "GetAsync");

        capture.Clear();
        (await provider.GetOrCreateAsync("k1", _ => Task.FromResult("other"))).Value.Should().Be("val1");
        await provider.SetWithTagsAsync("k2", "val2", ["rtag1"]);
        await provider.ExistsAsync("k1");
        await provider.GetManyAsync<string>(["k1", "k_missing"]);
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.hits" && m.Provider == "redis" && m.Operation == "GetManyAsync");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.misses" && m.Provider == "redis" && m.Operation == "GetManyAsync");

        await provider.SetManyAsync([new KeyValuePair<string, string>("p1", "vp1"), new KeyValuePair<string, string>("rm1", "vrm1")]);
        await provider.ExpireAsync("k1", TimeSpan.FromMinutes(2));
        await provider.RefreshAsync("k1");
        await provider.RemoveAsync("k1");
        await provider.RemoveManyAsync(["rm1"]);
        await provider.RemoveByPrefixAsync("p");
        await provider.RemoveByTagAsync("rtag1");
        await provider.RemoveByTagsAsync(["rtag1", "rtag2"]);

        string[] expectedOps =
        [
            "get_or_create", "set_with_tags", "exists", "get_many", "set_many",
            "expire", "refresh", "remove", "remove_many", "remove_by_prefix",
            "remove_by_tag", "remove_by_tags"
        ];
        foreach (var op in expectedOps)
        {
            capture.StoppedActivities.Should().Contain(
                a => a.IsStopped && (string?)a.GetTagItem("cache.provider") == "redis" && (string?)a.GetTagItem("cache.operation") == op,
                $"expected redis span for operation '{op}'");
        }

        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "redis" && m.EvictionReason == "explicit");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "redis" && m.EvictionReason == "explicit_bulk");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "redis" && m.EvictionReason == "prefix");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.evictions" && m.Provider == "redis" && m.EvictionReason == "tag");

        // 2. Deserialization, Serialization, Factory, Connection & FailOpen error metrics
        await provider.SetAsync("corrupt", "not-an-integer-json");
        capture.Clear();
        (await provider.GetAsync<int>("corrupt")).IsFailure.Should().BeTrue();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "DESERIALIZATION_FAILED");

        capture.Clear();
        (await provider.GetManyAsync<int>(["corrupt"])).IsFailure.Should().BeTrue();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "DESERIALIZATION_FAILED");

        capture.Clear();
        (await provider.GetOrCreateAsync<string>("factory_err", _ => throw new InvalidOperationException("factory boom"))).IsFailure.Should().BeTrue();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "FACTORY_FAILED");

        await using var badSerializerProvider = new RedisCacheProvider(
            sim.Multiplexer,
            Options.Create(new RedisCacheOptions { InstanceName = "rtel", Serializer = new ThrowingCacheSerializer() }),
            NullLogger<RedisCacheProvider>.Instance,
            serializer: new ThrowingCacheSerializer(),
            timeProvider: clock);
        capture.Clear();
        (await badSerializerProvider.SetAsync("ser_err", "v")).IsFailure.Should().BeTrue();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "SERIALIZATION_FAILED");

        var deadMux = Substitute.For<IConnectionMultiplexer>();
        var deadDb = Substitute.For<IDatabase>();
        deadMux.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(deadDb);
        deadDb.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns<Task<RedisValue>>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", null, CommandStatus.Unknown));
        deadDb.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns<Task<RedisValue[]>>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", null, CommandStatus.Unknown));
        deadDb.KeyExistsAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns<Task<bool>>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", null, CommandStatus.Unknown));

        await using var failOpenProvider = new RedisCacheProvider(
            deadMux,
            Options.Create(new RedisCacheOptions { FailOpen = true, MaxRetries = 0 }),
            NullLogger<RedisCacheProvider>.Instance,
            serializer: null,
            timeProvider: clock);

        capture.Clear();
        (await failOpenProvider.GetAsync<string>("fo:1")).IsSuccess.Should().BeTrue();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "CONNECTION_FAILED");
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "FAIL_OPEN_MISS");

        capture.Clear();
        (await failOpenProvider.GetManyAsync<string>(["fo:1"])).IsSuccess.Should().BeTrue();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "FAIL_OPEN_MISS");

        capture.Clear();
        (await failOpenProvider.ExistsAsync("fo:1")).Value.Should().BeFalse();
        capture.Metrics.Should().Contain(m => m.Instrument == "cache.errors" && m.Provider == "redis" && m.ErrorCode == "FAIL_OPEN_EXISTS");
    }

    [Fact]
    public async Task CachingRedisServiceCollectionExtensions_AllOverloads_RegisterResolvableDistributedAndProviderBindings()
    {
        var sim = new StatefulRedisSimulator();

        // 1. AddRedisDistributedCache(multiplexer) & AddRedisDistributedCache(factory)
        var s1 = new ServiceCollection();
        s1.AddRedisDistributedCache(sim.Multiplexer, o => o.InstanceName = "d1");
        await using (var sp1 = s1.BuildServiceProvider())
        {
            sp1.GetRequiredService<IDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp1.GetRequiredService<IBufferDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp1.GetRequiredService<IOptions<RedisCacheOptions>>().Value.InstanceName.Should().Be("d1");
        }

        var s2 = new ServiceCollection();
        s2.AddRedisDistributedCache(_ => sim.Multiplexer, o => o.InstanceName = "d2");
        await using (var sp2 = s2.BuildServiceProvider())
        {
            sp2.GetRequiredService<IDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp2.GetRequiredService<IBufferDistributedCache>().Should().BeOfType<RedisDistributedCache>();
            sp2.GetRequiredService<IOptions<RedisCacheOptions>>().Value.InstanceName.Should().Be("d2");
        }

        // 2. AddRedisCaching with TenantPartitionedCache re-application
        var s3 = new ServiceCollection();
        s3.AddTenantPartitionedCache(_ => "tenant-alpha");
        s3.AddRedisCaching(sim.Multiplexer);
        await using (var sp3 = s3.BuildServiceProvider())
        {
            sp3.GetRequiredService<ICacheProvider>().Should().BeOfType<TenantPartitionedCacheProvider>();
            sp3.GetRequiredService<ITaggedCacheProvider>().Should().BeOfType<TenantPartitionedCacheProvider>();
        }
    }
}
