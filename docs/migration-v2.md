# Migration Guide — `EricksonLopez.Caching` v1.0.0 to v2.0.0

This guide documents all breaking changes and recommended migration paths when upgrading `EricksonLopez.Caching` and `EricksonLopez.Caching.Redis` from **NuGet v1.0.0** to **v2.0.0**.

---

## Summary of Breaking Changes (v1.0.0 -> v2.0.0)

| Id | Package | Dimension | Symbol / Contract | Migration Summary |
|---|---|---|---|---|
| **BC-012** | `EricksonLopez.Caching.Redis` | Behavioral / Validation | `RedisCacheProvider.ValidateKey` | Keys starting with `"tag:"` or ending with `":__lock"`, `":__tags"`, or `":__sliding"` now throw `ArgumentException`. |
| **BC-013** | `EricksonLopez.Caching` | Behavioral / Wire | `TenantPartitionedCacheProvider` | `tenantId` and `tag` segments are URL-encoded (`Uri.EscapeDataString`). |
| **BC-014** | `EricksonLopez.Caching.Redis` | Behavioral / Config | `RedisCacheOptions` | Negative or zero durations and `MaxRetries < 0` throw `ArgumentOutOfRangeException` eagerly on assignment. |
| **BC-015** | `EricksonLopez.Caching` | Behavioral / Security | `TenantPartitionedCacheProvider` | Null, empty, or whitespace tenant IDs fail closed with `InvalidOperationException` instead of falling back to `"default:*"`. |
| **BC-016** | `EricksonLopez.Caching` | Behavioral / Resilience | `HybridCacheProvider` | `failOpenOnRemoval` defaults to `false`; L2->L1 promotion uses a bounded 30s default TTL (`DefaultLocalPromotionDuration`). |
| **BC-017** | `EricksonLopez.Caching` | Behavioral / Telemetry | `CacheDiagnostics` | `ActivitySource` and `Meter` versions updated to `"2.0.0"`; `IncludeSensitiveKeyTags` defaults to `false` (`"[redacted]"`), and `StartActivity` accepts optional `includeSensitiveKey`. |
| **BC-018** | `EricksonLopez.Caching` | Binary / Source ABI | `ICacheProvider.ExistsAsync`, `ICacheInvalidator.InvalidateAsync` | Removed permissive default interface implementations; custom implementations must implement both methods explicitly. |
| **BC-019** | `EricksonLopez.Caching` | Dependency Upgrade | `EricksonLopez.Result` (`3.0.0` -> `4.0.0`) | Updated `EricksonLopez.Result` dependency baseline to `4.0.0`. |
| **BC-020** | `EricksonLopez.Caching`, `.Redis` | TFM Baseline | Pure `.NET 10.0 LTS` (`net10.0`) | Dropped `net8.0` and `net9.0` target frameworks; standardized exclusively on `net10.0`. |

---

## Detailed Upgrade Instructions

### 1. Explicit `ICacheProvider.ExistsAsync` and `ICacheInvalidator.InvalidateAsync` (`BC-018`)

Custom implementations of `ICacheProvider` or `ICacheInvalidator` can no longer rely on default interface methods:

```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

public sealed class CustomCacheProvider : ICacheProvider
{
    public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        // Implement explicit existence probe
        return Task.FromResult(Result<bool>.Success(false));
    }

    // Remaining ICacheProvider members...
}
```

### 2. Fail-Closed Multi-Tenant Isolation & Escaped Keys (`BC-013`, `BC-015`)

`TenantPartitionedCacheProvider` now rejects missing tenant identifiers and escapes reserved URI delimiters (`:` / `/`) inside `tenantId` and `tag` segments:

- Ensure background workers either inject an explicit tenant identifier (such as `"system"`) or inject the non-partitioned provider for global keys.
- When inspecting raw underlying Redis or memory keys in tests, compare against `$"tenant:{Uri.EscapeDataString(tenantId)}:{key}"`.

### 3. Fail-Closed Removal & Bounded L1 Promotion in `HybridCacheProvider` (`BC-016`)

`HybridCacheProvider(localCache, distributedCache)` now defaults `failOpenOnRemoval` to `false` and bounds L2-to-L1 promotions to `DefaultLocalPromotionDuration` (30 seconds):

```csharp
// Before (v1.0.0): fail-open removal defaulted to true
var hybrid = new HybridCacheProvider(l1, l2);

// After (v2.0.0): pass failOpenOnRemoval: true explicitly only if stale L2 tolerance is intended
var hybridFailOpen = new HybridCacheProvider(l1, l2, failOpenOnRemoval: true, defaultLocalPromotionDuration: TimeSpan.FromMinutes(1));
```

### 4. Telemetry PII Redaction (`BC-017`)

`CacheDiagnostics.IncludeSensitiveKeyTags` defaults to `false`, emitting `"[redacted]"` for `cache.key` tags. Opt in only if all keys are guaranteed free of PII:

```csharp
CacheDiagnostics.IncludeSensitiveKeyTags = true;
```

### 5. Reserved Redis Key Affixes & Option Bounds (`BC-012`, `BC-014`)

- Do not pass user keys starting with `"tag:"` or ending with `":__lock"`, `":__tags"`, or `":__sliding"` to `RedisCacheProvider`.
- Ensure `RedisCacheOptions.DefaultAbsoluteExpiration`, `LockTimeout`, and `LockRetryInterval` are strictly positive (`<= 3,650` days / `CacheEntryOptions.MaxAllowedDuration`), `RetryDelay` and `MaxLockWaitTime` are non-negative (`<= 3,650` days), and `MaxRetries >= 0`.

---

## Adopting Microsoft `HybridCache` (`MicrosoftHybridCacheProvider`)

v2.0.0 introduces `MicrosoftHybridCacheProvider` (wrapping `Microsoft.Extensions.Caching.Hybrid.HybridCache`) and `RedisDistributedCache` (`IBufferDistributedCache`) with full multi-tenant isolation and source-generated Native AOT serializer support:

```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddRedisDistributedCache(options =>
{
    options.Configuration = "redis:6379";
    options.InstanceName = "catalog";
});
services.AddMicrosoftHybridCache(jsonSerializerContext: AppJsonContext.Default);
services.AddTenantPartitionedCache(_ => tenantAccessor.TenantId);

[JsonSerializable(typeof(ProductDto))]
internal sealed partial class AppJsonContext : JsonSerializerContext { }
```

### Migrating From `IMemoryCache` / `IDistributedCache`

- **From `IMemoryCache`**: Use `MemoryCacheProvider` (or `services.AddMemoryCacheProvider(...)`) to gain `Result<T>` error handling, stampede-safe `GetOrCreateAsync`, batch operations (`GetManyAsync`, `SetManyAsync`, `RemoveManyAsync`), and tag invalidation (`ITaggedCacheProvider`).
- **From `IDistributedCache`**: Use `RedisCacheProvider` (`services.AddRedisCaching(...)`), `RedisDistributedCache` (`services.AddRedisDistributedCache(...)`), or `MicrosoftHybridCacheProvider` (`services.AddMicrosoftHybridCache(...)`).
