# Best Practices — `EricksonLopez.Caching`

---

## 1. Key Naming & Reserved Affix Hygiene

Use `:` as the namespace delimiter:

```text
{domain}:{aggregate}:{id}[:{projection}]
```

Examples:
- `catalog:product:42`
- `catalog:product:42:summary`
- `orders:order:1001:items`

**Avoid**:
- Generic unprefixed keys like `"data"` or `"cache"`.
- Reserved Redis metadata affixes (`tag:*`, `*:__lock`, `*:__tags`, `*:__sliding`), which `RedisCacheProvider` rejects with `ArgumentException` (`BC-012`).

---

## 2. Recommended TTL Policies by Data Category

| Data Category | Recommended TTL | Invalidation Strategy |
|---|---|---|
| Configuration / Feature flags | 5–15 minutes | Prefix / Tag (`RemoveByTagAsync`) |
| Product Catalog | 30 minutes – 2 hours | Tag-based (`category`, `product:id`) |
| Real-time Pricing | 30 seconds – 2 minutes | Short TTL with single-flight protection |
| User Sessions | Sliding 30 minutes | Absolute ceiling via `AbsoluteExpirationRelativeToNow` |
| Reference Data (currencies, countries) | 24 hours | Long TTL |
| Expensive Aggregations / Reports | 1–4 hours | Pre-warmed + `FailSafeMaxStale` |

---

## 3. Always Prefer `GetOrCreateAsync` on Concurrent Read Paths

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace BestPractices;

public static class ReadThroughPattern
{
    public static Task<Result<string>> LoadAsync(ICacheProvider cache, CancellationToken ct) =>
        cache.GetOrCreateAsync(
            "product:42",
            token => Task.FromResult("ProductPayload"),
            CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(15)),
            ct);
}
```

---

## 4. Propagate `CancellationToken` & Inspect `Result<T>` Explicitly

```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace BestPractices;

public static class ResultInspectionPattern
{
    public static async Task<string?> TryReadAsync(ICacheProvider cache, CancellationToken ct)
    {
        Result<string?> result = await cache.GetAsync<string>("product:42", ct);
        if (result.IsSuccess && result.Value is not null)
        {
            return result.Value;
        }

        return null;
    }
}
```

---

## 5. Bound `MemoryCacheOptions` in Production

```csharp
using System;
using EricksonLopez.Caching;
using Microsoft.Extensions.DependencyInjection;

namespace BestPractices;

public static class MemoryConfigurationPattern
{
    public static void Configure(IServiceCollection services, bool isProduction)
    {
        services.AddMemoryCacheProvider(opt =>
        {
            opt.MaxCapacity = isProduction ? 100_000 : 1_000;
            opt.CompactPercentage = 0.25;
            opt.DefaultAbsoluteExpiration = TimeSpan.FromMinutes(15);
            opt.ExpirationScanFrequency = TimeSpan.FromMinutes(5);
        });
    }
}
```

---

## 6. Asymmetric Hybrid TTLs (`LocalCacheDuration <= DistributedCacheDuration`)

Per [ADR-006](../adr/adr-006-backplane-excluded-from-core.md), bound L1 local staleness using short `LocalCacheDuration` (e.g., 30 seconds) and longer `DistributedCacheDuration` (e.g., 1–2 hours). Keep `HybridCacheProvider`'s default `failOpenOnRemoval: false` so distributed invalidation errors are surfaced rather than masked.

---

## 7. Fail-Closed Multi-Tenancy (`TenantPartitionedCacheProvider`)

Register `AddTenantPartitionedCache(...)` and always supply a non-whitespace tenant identifier (e.g., `"system"` for non-tenant background jobs). Never catch and ignore missing tenant exceptions by falling back to a shared namespace.

---

## 8. Native AOT Serialization (`JsonSerializerContext`)

Configure source-generated `JsonSerializerContext` across both providers:
- `SystemTextJsonCacheSerializer(MyJsonContext.Default)` or `RedisCacheOptions.JsonSerializerContext` for `RedisCacheProvider`.
- `AddMicrosoftHybridCache(jsonSerializerContext: MyJsonContext.Default)` alongside `AddRedisDistributedCache(...)` for `MicrosoftHybridCacheProvider`.

---

## 9. OpenTelemetry & PII Protection

Subscribe to `CacheDiagnostics.MeterName` and `CacheDiagnostics.ActivitySourceName`, and keep `CacheDiagnostics.IncludeSensitiveKeyTags = false` (the default) unless every key is guaranteed free of PII.

---

## 10. Singleton Provider Lifetimes

`MemoryCacheProvider`, `HybridCacheProvider`, `MicrosoftHybridCacheProvider`, `RedisCacheProvider`, and `TenantPartitionedCacheProvider` must be registered as **Singletons** (the built-in DI extensions enforce this automatically). `ICacheInvalidator` is registered as **Scoped** for command handlers.
