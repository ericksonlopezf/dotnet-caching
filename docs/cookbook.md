# Cookbook — `EricksonLopez.Caching`

> Production-ready C# 14 recipes derived exclusively from the verified public API inventory in [`docs/showcase/api-inventory.md`](showcase/api-inventory.md). Every recipe uses explicit `using` directives and compiles under `<ImplicitUsings>disable</ImplicitUsings>`.

---

## Recipe 1: Simple Caching with Absolute Expiration

### Problem
Cache the result of an expensive computation and expire it deterministically after a fixed duration without throwing exceptions on cache misses.

### Solution
Use `MemoryCacheProvider` with `CacheEntryOptions.FromAbsolute` and inspect `Result<T?>.IsSuccess` and `Result<T?>.Value` to distinguish hits from misses.

### Complete Code
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace CachingCookbook.Recipe01;

public sealed record MonthlyReport(string Period, decimal TotalRevenue);

public static class ReportCacheExample
{
    public static async Task<MonthlyReport?> LoadReportAsync()
    {
        using var cache = new MemoryCacheProvider();
        var options = CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10));

        await cache.SetAsync("report:monthly:2026-10", new MonthlyReport("2026-10", 125_000m), options);

        Result<MonthlyReport?> result = await cache.GetAsync<MonthlyReport>("report:monthly:2026-10");
        if (result.IsSuccess && result.Value is not null)
        {
            return result.Value;
        }

        return null;
    }
}
```

### Explanation
1. `CacheEntryOptions.FromAbsolute` sets `AbsoluteExpirationRelativeToNow` and validates `TimeSpan.Zero < duration <= CacheEntryOptions.MaxAllowedDuration`.
2. `SetAsync` stores the entry under `"report:monthly:2026-10"` and returns `Result<bool>.Success(true)`.
3. `GetAsync<MonthlyReport>` returns `Result<MonthlyReport?>.Success(default)` on a miss; it never returns `Result.Failure` for an absent key.

### Best Practices
- Prefer `GetOrCreateAsync` on read-through hot paths so concurrent misses coalesce automatically.
- Dispose standalone `MemoryCacheProvider` instances via `using` or register them as singletons in DI.

### Common Pitfalls
- Passing `TimeSpan.Zero` or a duration exceeding `3650` days throws `ArgumentOutOfRangeException`.
- Checking `result.IsFailure` to detect a cache miss; misses return `Result.Success(null)`.

---

## Recipe 2: Single-Flight Read-Through with Stampede Protection

### Problem
Prevent hundreds of concurrent callers on a cold or expired cache key from flooding the backing database with identical queries.

### Solution
Use `ICacheProvider.GetOrCreateAsync<T>` so concurrent in-process callers synchronize on a reference-counted per-key `SemaphoreSlim` (and distributed `SETNX` lease when backed by `RedisCacheProvider`).

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace CachingCookbook.Recipe02;

public sealed record ProductDto(int Id, string Name, decimal Price);

public interface IProductRepository
{
    Task<ProductDto> FindProductAsync(int id, CancellationToken cancellationToken);
}

public static class StampedeShieldExample
{
    public static async Task<Result<ProductDto>> GetProductAsync(
        ICacheProvider cache,
        IProductRepository repository,
        int productId,
        CancellationToken cancellationToken)
    {
        return await cache.GetOrCreateAsync(
            key: $"catalog:product:{productId}",
            factory: ct => repository.FindProductAsync(productId, ct),
            options: CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(30)),
            cancellationToken: cancellationToken);
    }
}
```

### Explanation
1. Fast-path reads hit memory without acquiring any lock.
2. On a miss, `MemoryCacheProvider` acquires a per-key `LockHolder` semaphore and re-checks the dictionary before invoking `factory`.
3. Only the single leader thread executes `repository.FindProductAsync`; concurrent callers await the semaphore and read the populated entry, recording `cache.stampedes_prevented`.

### Best Practices
- Always forward the `CancellationToken` provided to the factory delegate so caller cancellation decouples cleanly.
- Size TTLs according to business staleness tolerance rather than arbitrary low intervals.

### Common Pitfalls
- Calling `GetAsync` followed by `SetAsync` manually reintroduces race conditions and stampedes.
- Passing `null` for `key` or `factory` triggers `ArgumentNullException`.

---

## Recipe 3: Multi-Tier Hybrid Caching with Independent L1 and L2 TTLs

### Problem
Serve hot reads at sub-microsecond L1 memory latency while coordinating shared L2 Redis state with a longer distributed retention window and bounded L1 staleness (`ADR-006`).

### Solution
Compose `HybridCacheProvider` with separate L1 (`MemoryCacheProvider`) and L2 (`RedisCacheProvider`) instances and configure asymmetric expiration using `HybridCacheEntryOptions.FromDurations`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;

namespace CachingCookbook.Recipe03;

public sealed record CatalogItemDto(int Id, string Sku);

public static class HybridCompositionExample
{
    public static async Task<Result<CatalogItemDto>> RunAsync(CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddMemoryCacheProvider(o => o.MaxCapacity = 50_000);
        services.AddRedisCaching(o =>
        {
            o.Configuration = "localhost:6379,abortConnect=false";
            o.InstanceName = "catalog";
            o.FailOpen = true;
        });
        services.AddHybridCache(
            localCacheFactory: sp => sp.GetRequiredService<MemoryCacheProvider>(),
            distributedCacheFactory: sp => sp.GetRequiredService<RedisCacheProvider>());

        using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<ICacheProvider>();

        var options = HybridCacheEntryOptions.FromDurations(
            localDuration: TimeSpan.FromSeconds(30),
            distributedDuration: TimeSpan.FromHours(1));

        return await cache.GetOrCreateAsync(
            key: "catalog:item:100",
            factory: _ => Task.FromResult(new CatalogItemDto(100, "SKU-100")),
            options: options,
            cancellationToken: cancellationToken);
    }
}
```

### Explanation
1. `AddHybridCache` wires `HybridCacheProvider` with `MemoryCacheProvider` as L1 and `RedisCacheProvider` as L2.
2. `HybridCacheEntryOptions.FromDurations` splits `LocalCacheDuration` (30s) to L1 and `DistributedCacheDuration` (1h) to L2.
3. `HybridCacheProvider` defaults `failOpenOnRemoval` to `false` so distributed invalidation failures are never silently masked, and caps L2-to-L1 promotions at `DefaultLocalPromotionDuration` (30s).

### Best Practices
- Always keep `LocalCacheDuration` significantly shorter than `DistributedCacheDuration` to bound cross-node L1 staleness without a Pub/Sub backplane.
- Never alias the same `MemoryCacheProvider` instance as both L1 and L2 in production.

### Common Pitfalls
- Omitting `failOpenOnRemoval: true` when intentionally tolerating L2 unavailability during cache deletes causes `RemoveAsync` to return `Result.Failure`.
- Enabling `FailOpen = true` on `RedisCacheOptions` while expecting `GetAsync` to report Redis outages as `Result.Failure`.

---

## Recipe 4: Microsoft `HybridCache` with Native AOT and Redis L2 (`ADR-050`)

### Problem
Adopt .NET 10 `Microsoft.Extensions.Caching.Hybrid.HybridCache` backed by Redis L2 while preserving `Result<T>` error contracts, tag invalidation, and zero-reflection Native AOT serialization.

### Solution
Register `AddRedisDistributedCache` (`IBufferDistributedCache`) and `AddMicrosoftHybridCache` with a source-generated `JsonSerializerContext`.

### Complete Code
```csharp
using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;

namespace CachingCookbook.Recipe04;

public sealed record InventorySnapshot(string Sku, int Available);

[JsonSerializable(typeof(InventorySnapshot))]
internal sealed partial class InventoryJsonContext : JsonSerializerContext
{
}

public static class MicrosoftHybridExample
{
    public static async Task<Result<InventorySnapshot>> RunAsync(CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddRedisDistributedCache(options =>
        {
            options.Configuration = "localhost:6379,abortConnect=false";
            options.InstanceName = "inventory";
        });
        services.AddMicrosoftHybridCache(
            configure: options =>
            {
                options.MaximumPayloadBytes = 1024 * 1024;
            },
            jsonSerializerContext: InventoryJsonContext.Default);
        services.AddTenantPartitionedCache(_ => "tenant-east");

        using var sp = services.BuildServiceProvider();
        var cache = sp.GetRequiredService<ICacheProvider>();

        return await cache.GetOrCreateAsync(
            key: "stock:sku-42",
            factory: _ => Task.FromResult(new InventorySnapshot("SKU-42", 18)),
            options: HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(30)),
            cancellationToken: cancellationToken);
    }
}
```

### Explanation
1. `AddRedisDistributedCache` registers `RedisDistributedCache` as `IDistributedCache` and `IBufferDistributedCache` without overwriting `ICacheProvider`.
2. `AddMicrosoftHybridCache` registers `MicrosoftHybridCacheProvider` and attaches `SystemTextJsonHybridCacheSerializerFactory` for reflection-free `JsonTypeInfo<T>` serialization.
3. Prior `AddTenantPartitionedCache` registrations are preserved automatically via `ReapplyTenantPartitionIfConfigured`.

### Best Practices
- Decorate every DTO cached through `MicrosoftHybridCacheProvider` with `[JsonSerializable(typeof(TDto))]` on your `JsonSerializerContext`.
- Call `AddRedisDistributedCache` instead of `AddRedisCaching` when using `MicrosoftHybridCacheProvider` as your primary `ICacheProvider`.

### Common Pitfalls
- Forgetting to register a payload type on `JsonSerializerContext` causes fallback or serialization failure under Native AOT.

---

## Recipe 5: Semantic Tag-Based Invalidation Across Projections

### Problem
Invalidate multiple disparate read models (detail view, card view, inventory summary) atomically when a domain entity changes.

### Solution
Store entries with tags via `ITaggedCacheProvider.SetWithTagsAsync` (or `CacheEntryOptions.Tags`) and evict them through `ICacheInvalidator.InvalidateByTagAsync`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace CachingCookbook.Recipe05;

public static class TaggedInvalidationExample
{
    public static async Task<Result<bool>> UpdateAndInvalidateAsync(CancellationToken cancellationToken)
    {
        using var cache = new MemoryCacheProvider();
        ITaggedCacheProvider tagged = cache;
        ICacheInvalidator invalidator = new CacheInvalidator(cache);

        var ttl = CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1));
        await tagged.SetWithTagsAsync("product:42:detail", "DetailPayload", ["products", "product:42"], ttl, cancellationToken);
        await tagged.SetWithTagsAsync("product:42:card", "CardPayload", ["products", "product:42"], ttl, cancellationToken);

        return await invalidator.InvalidateByTagAsync("product:42", cancellationToken);
    }
}
```

### Explanation
1. `MemoryCacheProvider` maintains bidirectional `_keyTags` and `_tagKeys` indices under striped key locks (`KeyStripe -> tagSet`).
2. `CacheInvalidator.InvalidateByTagAsync` checks `ITaggedCacheProvider` support and delegates to `RemoveByTagAsync`.
3. Both `"product:42:detail"` and `"product:42:card"` are evicted and their tag index buckets are cleaned up.

### Best Practices
- Inject `ICacheInvalidator` into CQRS command handlers instead of coupling write handlers to `ICacheProvider`.
- Use granular entity tags (`"product:42"`) alongside coarse collection tags (`"products"`).

### Common Pitfalls
- Calling `InvalidateByTagAsync` on a provider that only implements `ICacheProvider` (not `ITaggedCacheProvider`) returns `Result.Failure` with code `Cache.TagsNotSupported`.
- Passing empty or whitespace tags returns `Cache.InvalidTag` (on `ICacheInvalidator`) or throws `ArgumentException` (on `ITaggedCacheProvider`).

---

## Recipe 6: Scoped Prefix Eviction and Guarded Keyspace Sweeps

### Problem
Evict all keys under a bounded subsystem or aggregate prefix without scanning unrelated keys or risking whole-cache wipeouts.

### Solution
Invoke `ICacheInvalidator.InvalidateByPrefixAsync` or `ICacheProvider.RemoveByPrefixAsync` with an explicit non-whitespace prefix.

### Complete Code
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace CachingCookbook.Recipe06;

public static class PrefixSweepExample
{
    public static async Task<Result<bool>> PurgeOrdersAsync(CancellationToken cancellationToken)
    {
        using var cache = new MemoryCacheProvider();
        await cache.SetAsync("orders:1001:header", "H1", cancellationToken: cancellationToken);
        await cache.SetAsync("orders:1002:header", "H2", cancellationToken: cancellationToken);
        await cache.SetAsync("catalog:1:header", "C1", cancellationToken: cancellationToken);

        ICacheInvalidator invalidator = new CacheInvalidator(cache);
        return await invalidator.InvalidateByPrefixAsync("orders:", cancellationToken);
    }
}
```

### Explanation
1. `InvalidateByPrefixAsync` rejects empty or whitespace prefixes with `Cache.InvalidPrefix` (while `RemoveByPrefixAsync` throws `ArgumentException`).
2. `MemoryCacheProvider` evicts matching keys and cleans up their associated tag mappings atomically per key stripe.
3. In `RedisCacheProvider`, prefix removal escapes Redis glob characters and executes non-blocking `SCAN` + `UNLINK` Lua scripts across standalone or clustered endpoints.

### Best Practices
- Always terminate namespace prefixes with a colon delimiter (`"orders:"` instead of `"orders"`) to avoid matching sibling prefixes like `"orders-archive:"`.

### Common Pitfalls
- Passing `""` or `"   "` to `RemoveByPrefixAsync` throws `ArgumentException` by design to prevent accidental full-cache wipeouts.

---

## Recipe 7: Resilient Fail-Safe Stale Serving During Origin Outages

### Problem
Keep serving read traffic when the origin database or downstream API fails transiently after a cache entry's fresh TTL expires.

### Solution
Configure `CacheEntryOptions.FromAbsoluteWithFailSafe(duration, maxStale)` so `GetOrCreateAsync` falls back to the expired entry within the `FailSafeMaxStale` grace window when the factory throws.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace CachingCookbook.Recipe07;

public static class FailSafeExample
{
    public static async Task<Result<string>> GetRatesWithFailSafeAsync(
        ICacheProvider cache,
        Func<CancellationToken, Task<string>> liveFetcher,
        CancellationToken cancellationToken)
    {
        var options = CacheEntryOptions.FromAbsoluteWithFailSafe(
            duration: TimeSpan.FromMinutes(5),
            maxStale: TimeSpan.FromHours(4));

        return await cache.GetOrCreateAsync(
            key: "fx:usd-eur",
            factory: liveFetcher,
            options: options,
            cancellationToken: cancellationToken);
    }
}
```

### Explanation
1. During the first 5 minutes, `GetOrCreateAsync` returns the fresh cached value directly.
2. Once 5 minutes elapse, `GetOrCreateAsync` attempts to refresh via `liveFetcher`.
3. If `liveFetcher` throws a non-cancellation exception while `now <= expiration + 4h`, `MemoryCacheProvider` serves the stale value as `Result<string>.Success` and records a `"fail-safe"` hit.

### Best Practices
- Use fail-safe stale serving for read-mostly reference data, rates, and catalogs where availability outweighs strict freshness.
- Combine with `MemoryCacheOptions.ExpirationScanFrequency` so entries past `FailSafeMaxStale` are deterministically reclaimed.

### Common Pitfalls
- Never enable `FailSafeMaxStale` on authorization tokens, security permissions, or financial balances where stale values compromise correctness.
- `GetAsync<T>` never returns expired fail-safe entries; stale fallback is reserved for `GetOrCreateAsync` when the factory fails.

---

## Recipe 8: Fail-Closed Multi-Tenant Key & Tag Isolation

### Problem
Isolate cache keys and tags per tenant in a multi-tenant SaaS service while preventing colon-injection key spoofing and unauthenticated fallback leaks.

### Solution
Wrap any `ICacheProvider` in `TenantPartitionedCacheProvider` (or register via `AddTenantPartitionedCache`) and use `ClearCurrentTenantAsync` for tenant-scoped purges.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace CachingCookbook.Recipe08;

public static class MultiTenantExample
{
    public static async Task<Result<bool>> IsolateAndPurgeAsync(CancellationToken cancellationToken)
    {
        using var inner = new MemoryCacheProvider();
        string? activeTenant = "org:acme";
        var tenantCache = new TenantPartitionedCacheProvider(inner, () => activeTenant);

        await tenantCache.SetWithTagsAsync(
            key: "settings:billing",
            value: "ProPlan",
            tags: ["billing"],
            options: CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(15)),
            cancellationToken: cancellationToken);

        return await tenantCache.ClearCurrentTenantAsync(cancellationToken);
    }
}
```

### Explanation
1. `TenantPartitionedCacheProvider` resolves the tenant ID per operation and encodes it with `Uri.EscapeDataString` (`"org:acme"` -> `"org%3Aacme"`).
2. Keys are formatted as `tenant:org%3Aacme:settings:billing` and tags as `tenant:org%3Aacme:tag:billing`.
3. If `tenantIdResolver` returns `null`, `""`, or whitespace, `TenantPartitionedCacheProvider` fails closed by throwing `InvalidOperationException`.

### Best Practices
- Supply an explicit system tenant identifier (e.g., `"system"`) for background jobs or inject the unwrapped `ICacheProvider` for genuinely global keys.
- Use `ClearCurrentTenantAsync` during tenant offboarding or subscription tier resets.

### Common Pitfalls
- Allowing `tenantIdResolver` to return `null` on unauthenticated requests throws `InvalidOperationException` (`BC-015`).

---

## Recipe 9: Native AOT Serialization with `SystemTextJsonCacheSerializer`

### Problem
Eliminate `IL2026` / `IL3050` trimming and Native AOT reflection errors when serializing DTOs into Redis.

### Solution
Define a `partial JsonSerializerContext` and pass it directly to `SystemTextJsonCacheSerializer(JsonSerializerContext)` or `RedisCacheOptions.JsonSerializerContext`.

### Complete Code
```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.DependencyInjection;

namespace CachingCookbook.Recipe09;

public sealed record OrderDto(int OrderId, decimal Amount);

[JsonSerializable(typeof(OrderDto))]
internal sealed partial class OrderJsonContext : JsonSerializerContext
{
}

public static class NativeAotSerializerExample
{
    public static ServiceProvider BuildAotRedisContainer()
    {
        var services = new ServiceCollection();
        services.AddRedisCaching(options =>
        {
            options.Configuration = "localhost:6379,abortConnect=false";
            options.InstanceName = "orders";
            options.JsonSerializerContext = OrderJsonContext.Default;
        });
        return services.BuildServiceProvider();
    }

    public static byte[] SerializeDirect(OrderDto order)
    {
        var serializer = new SystemTextJsonCacheSerializer(OrderJsonContext.Default);
        return serializer.SerializeToUtf8Bytes(order);
    }
}
```

### Explanation
1. Passing `OrderJsonContext.Default` configures `RedisCacheProvider` to instantiate `new SystemTextJsonCacheSerializer(OrderJsonContext.Default)`.
2. `SystemTextJsonCacheSerializer` resolves `JsonTypeInfo<T>` from the source-generated context and serializes directly to UTF-8 bytes without runtime reflection.
3. If an unregistered type `T` is passed, `ResolveTypeInfo<T>` fails explicitly with `InvalidOperationException` naming the missing `[JsonSerializable]`.

### Best Practices
- Always prefer `SerializeToUtf8Bytes<T>` / `DeserializeFromUtf8Bytes<T>` over UTF-16 string methods on hot paths.
- Keep all cached DTOs listed on a centralized or per-module `JsonSerializerContext`.

### Common Pitfalls
- Relying on `SystemTextJsonCacheSerializer.Default` in `PublishAot=true` builds triggers reflection fallback failures at runtime.

---

## Recipe 10: High-Throughput Batch Operations (`GetManyAsync`, `SetManyAsync`, `RemoveManyAsync`)

### Problem
Reduce per-key roundtrips and lock overhead when hydrating or evicting dozens of related cache keys in one logical operation.

### Solution
Use `SetManyAsync`, `GetManyAsync`, and `RemoveManyAsync` on `ICacheProvider`.

### Complete Code
```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace CachingCookbook.Recipe10;

public static class BatchOperationsExample
{
    public static async Task<long> RunBatchCycleAsync(CancellationToken cancellationToken)
    {
        using var cache = new MemoryCacheProvider();
        var items = new Dictionary<string, string>
        {
            ["sku:1"] = "Keyboard",
            ["sku:2"] = "Mouse",
            ["sku:3"] = "Monitor"
        };

        await cache.SetManyAsync(items, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)), cancellationToken);
        Result<IReadOnlyDictionary<string, string>> hits = await cache.GetManyAsync<string>(["sku:1", "sku:2", "sku:missing"], cancellationToken);
        Result<long> removed = await cache.RemoveManyAsync(hits.Value.Keys, cancellationToken);
        return removed.IsSuccess ? removed.Value : 0;
    }
}
```

### Explanation
1. `SetManyAsync` populates all entries in one call.
2. `GetManyAsync<string>` returns a read-only dictionary containing only the keys that hit (`"sku:1"`, `"sku:2"`).
3. `RemoveManyAsync` evicts the specified keys and returns the exact deleted count (`2`).

### Best Practices
- Deduplicate key collections before passing large batches to minimize redundant Redis `MGET` / `DEL` work.

### Common Pitfalls
- Expecting missing keys to appear in the `GetManyAsync` dictionary with `null` values; only cache hits (including explicitly cached `null` entries) are included.

---

## Recipe 11: Bounded Memory Capacity & Active Background Expiration Sweeps

### Problem
Prevent unbounded heap growth and memory leaks in long-running in-process L1 caches under high key cardinality.

### Solution
Configure `MemoryCacheOptions.MaxCapacity`, `CompactPercentage`, `DefaultAbsoluteExpiration`, and `ExpirationScanFrequency` (and optionally call `RemoveExpiredEntries()` manually).

### Complete Code
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace CachingCookbook.Recipe11;

public static class BoundedMemoryExample
{
    public static async Task<int> RunBoundedCacheAsync()
    {
        var options = new MemoryCacheOptions
        {
            MaxCapacity = 50_000,
            CompactPercentage = 0.15,
            DefaultAbsoluteExpiration = TimeSpan.FromMinutes(15),
            ExpirationScanFrequency = TimeSpan.FromMinutes(2)
        };

        using var cache = new MemoryCacheProvider(options);
        await cache.SetAsync("ephemeral:1", "payload", CacheEntryOptions.FromAbsolute(TimeSpan.FromMilliseconds(1)));
        await Task.Delay(15);
        return cache.RemoveExpiredEntries();
    }
}
```

### Explanation
1. Setting `MaxCapacity` ensures `SetAsync` triggers LRU compaction once capacity is reached, evicting `CompactPercentage` (15%) of least-recently-accessed entries after sweeping expired entries.
2. `ExpirationScanFrequency` creates a background `ITimer` with `ExecutionContext.SuppressFlow()` that invokes `RemoveExpiredEntries()` and prunes empty tag buckets.
3. `DefaultAbsoluteExpiration` applies an implicit TTL to writes that omit per-entry expiration options.

### Best Practices
- Always set a finite `MaxCapacity` in production services to prevent out-of-memory conditions under adversarial key cardinality.

### Common Pitfalls
- Setting `CompactPercentage` outside `[0.05, 0.50]` throws `ArgumentOutOfRangeException`.

---

## Recipe 12: OpenTelemetry Metrics, Tracing, and PII Key Redaction

### Problem
Emit cache hit/miss/stampede/eviction/error metrics and distributed traces while preventing raw cache keys containing PII from leaking into trace spans.

### Solution
Subscribe to `CacheDiagnostics.MeterName` and `CacheDiagnostics.ActivitySourceName`, keeping `CacheDiagnostics.IncludeSensitiveKeyTags` at its secure `false` default.

### Complete Code
```csharp
using System.Diagnostics;
using EricksonLopez.Caching;

namespace CachingCookbook.Recipe12;

public static class DiagnosticsExample
{
    public static void CaptureRedactedTrace()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        using Activity? span = CacheDiagnostics.StartActivity("get", "memory", "user:alice@example.com");
        // span.GetTagItem("cache.key") == "[redacted]" unless IncludeSensitiveKeyTags == true
        CacheDiagnostics.RecordHit("memory", "get");
        CacheDiagnostics.RecordEviction("memory", "explicit", 1);
    }
}
```

### Explanation
1. `CacheDiagnostics` exposes `MeterName` and `ActivitySourceName` (`"EricksonLopez.Caching"`, v2.0.0) using zero external OpenTelemetry packages.
2. `StartActivity` emits `cache.key = "[redacted]"` by default (`BC-017`) unless `IncludeSensitiveKeyTags` or `includeSensitiveKey: true` is explicitly passed.
3. Metric counters (`cache.hits`, `cache.misses`, `cache.stampedes_prevented`, `cache.evictions`, `cache.errors`) record allocation-free `TagList` dimensions.

### Best Practices
- Keep `CacheDiagnostics.IncludeSensitiveKeyTags = false` in production unless keys are strictly opaque surrogate IDs.

### Common Pitfalls
- Filtering distributed traces by raw `cache.key` without opting in will only match `"[redacted]"`.
