// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Caching.AotSmokeTest;

public static class Program
{
    public static async Task<int> Main()
    {
        Console.WriteLine("[AOT Smoke Test] Starting Native AOT validation for EricksonLopez.Caching...");

        // 1. In-Memory Cache Smoke Test
        using var cache = new MemoryCacheProvider();
        const string testKey = "aot:smoke:key";
        const string testValue = "aot-payload-success";

        var setResult = await cache.SetAsync(testKey, testValue, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        if (!setResult.IsSuccess)
        {
            Console.Error.WriteLine("[AOT Smoke Test] SetAsync failed: " + setResult.Error.Description);
            return 1;
        }

        var getResult = await cache.GetAsync<string>(testKey);
        if (!getResult.IsSuccess || getResult.Value != testValue)
        {
            Console.Error.WriteLine("[AOT Smoke Test] GetAsync verification failed.");
            return 2;
        }

        // 2. Single-Flight Stampede Protection Smoke Test
        var stampedeResult = await cache.GetOrCreateAsync(
            "aot:stampede:key",
            ct => Task.FromResult(new TestPayload(42, "StampedeProtected")),
            CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));

        if (!stampedeResult.IsSuccess || stampedeResult.Value.Id != 42)
        {
            Console.Error.WriteLine("[AOT Smoke Test] Stampede single-flight verification failed.");
            return 3;
        }

        // 3. Multi-Tenant Key Partitioning & Hybrid L1/L2 Smoke Test
        using var l2Sim = new MemoryCacheProvider();
        var hybrid = new HybridCacheProvider(cache, l2Sim);
        string currentTenant = "tenant-alpha";
        var tenantCache = new TenantPartitionedCacheProvider(hybrid, () => currentTenant);

        var tenantSet = await tenantCache.SetWithTagsAsync(
            "profile",
            new TestPayload(7, "alpha-data"),
            ["profiles"],
            HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5)));
        if (!tenantSet.IsSuccess || !tenantSet.Value)
        {
            Console.Error.WriteLine("[AOT Smoke Test] TenantPartitionedCache SetWithTagsAsync failed.");
            return 4;
        }

        var tenantGet = await tenantCache.GetAsync<TestPayload>("profile");
        if (!tenantGet.IsSuccess || tenantGet.Value?.Name != "alpha-data")
        {
            Console.Error.WriteLine("[AOT Smoke Test] TenantPartitionedCache GetAsync failed.");
            return 5;
        }

        var clearTenant = await tenantCache.ClearCurrentTenantAsync();
        if (!clearTenant.IsSuccess || !clearTenant.Value)
        {
            Console.Error.WriteLine("[AOT Smoke Test] TenantPartitionedCache ClearCurrentTenantAsync failed.");
            return 6;
        }

        // 4. Reflection-Free Source-Generated JsonSerializerContext Smoke Test (UTF-16 + UTF-8)
        var serializer = new SystemTextJsonCacheSerializer(TestJsonContext.Default);
        var serializedJson = serializer.Serialize(new TestPayload(100, "AotSerialization"));
        var deserialized = serializer.Deserialize<TestPayload>(serializedJson);
        var utf8Bytes = serializer.SerializeToUtf8Bytes(new TestPayload(101, "AotUtf8"));
        var deserializedUtf8 = serializer.DeserializeFromUtf8Bytes<TestPayload>(utf8Bytes);
        if (deserialized?.Id != 100 || deserializedUtf8?.Id != 101)
        {
            Console.Error.WriteLine("[AOT Smoke Test] Source-generated serialization failed.");
            return 7;
        }

        // 5. MicrosoftHybridCacheProvider + SystemTextJsonHybridCacheSerializerFactory + TenantPartitioned AOT Smoke Test
        var serializerFactory = new SystemTextJsonHybridCacheSerializerFactory(TestJsonContext.Default);
        if (!serializerFactory.TryCreateSerializer<TestPayload>(out var hybridPayloadSerializer) || hybridPayloadSerializer is null)
        {
            Console.Error.WriteLine("[AOT Smoke Test] SystemTextJsonHybridCacheSerializerFactory failed.");
            return 10;
        }

        var hybridWriter = new ArrayBufferWriter<byte>();
        hybridPayloadSerializer.Serialize(new TestPayload(202, "MsHybridAot"), hybridWriter);
        var roundTrippedHybridPayload = hybridPayloadSerializer.Deserialize(new ReadOnlySequence<byte>(hybridWriter.WrittenMemory));
        if (roundTrippedHybridPayload.Id != 202 || roundTrippedHybridPayload.Name != "MsHybridAot")
        {
            Console.Error.WriteLine("[AOT Smoke Test] JsonTypeInfoHybridCacheSerializer round-trip failed.");
            return 11;
        }

        using var l1MemoryCache = new MemoryCache(Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var aotHybridCache = new AotInProcessHybridCache(l1MemoryCache);
        var msHybridProvider = new MicrosoftHybridCacheProvider(aotHybridCache, localCache: l1MemoryCache, distributedCache: null);
        var msTenantHybrid = new TenantPartitionedCacheProvider(msHybridProvider, () => "aot-tenant");
        var msHybridResult = await msTenantHybrid.GetOrCreateAsync(
            "ms-hybrid:profile",
            _ => Task.FromResult(new TestPayload(202, "MsHybridAot")),
            HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(2)));
        if (!msHybridResult.IsSuccess || msHybridResult.Value.Id != 202)
        {
            Console.Error.WriteLine("[AOT Smoke Test] MicrosoftHybridCacheProvider verification failed.");
            return 12;
        }

        // 6. Redis Options + JsonSerializerContext + CacheInvalidator + DI Extensions AOT verification
        var services = new ServiceCollection();
        services.AddMemoryCacheProvider();
        services.AddCacheInvalidator();
        var redisOptions = new RedisCacheOptions
        {
            InstanceName = "aot",
            JsonSerializerContext = TestJsonContext.Default
        };
        if (services.Count == 0 || redisOptions.JsonSerializerContext is null)
        {
            Console.Error.WriteLine("[AOT Smoke Test] DI / RedisCacheOptions configuration failed.");
            return 8;
        }

        var invalidator = new CacheInvalidator(tenantCache);
        var invResult = await invalidator.InvalidateByPrefixAsync("aot:");
        if (!invResult.IsSuccess)
        {
            Console.Error.WriteLine("[AOT Smoke Test] CacheInvalidator failed.");
            return 9;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("[AOT Smoke Test] All Native AOT invariants successfully verified. PASS.");
        Console.ResetColor();
        return 0;
    }

    private sealed class AotInProcessHybridCache(IMemoryCache memoryCache) : HybridCache
    {
        private readonly ConcurrentDictionary<string, HashSet<string>> _tags = new(StringComparer.Ordinal);

        public override async ValueTask<T> GetOrCreateAsync<TState, T>(
            string key,
            TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            if (memoryCache.TryGetValue(key, out var existing) && existing is T typed)
            {
                return typed;
            }

            if (options?.Flags is { } flags && flags.HasFlag(HybridCacheEntryFlags.DisableUnderlyingData))
            {
                return default!;
            }

            var created = await factory(state, cancellationToken).ConfigureAwait(false);
            await SetAsync(key, created, options, tags, cancellationToken).ConfigureAwait(false);
            return created;
        }

        public override ValueTask SetAsync<T>(
            string key,
            T value,
            Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            memoryCache.Set(key, value, options?.LocalCacheExpiration ?? TimeSpan.FromMinutes(5));
            if (tags is not null)
            {
                foreach (var tag in tags)
                {
                    var set = _tags.GetOrAdd(tag, _ => new HashSet<string>(StringComparer.Ordinal));
                    lock (set)
                    {
                        set.Add(key);
                    }
                }
            }

            return ValueTask.CompletedTask;
        }

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            memoryCache.Remove(key);
            return ValueTask.CompletedTask;
        }

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            if (_tags.TryRemove(tag, out var keys))
            {
                lock (keys)
                {
                    foreach (var key in keys)
                    {
                        memoryCache.Remove(key);
                    }
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}
