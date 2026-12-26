# API Reference — `EricksonLopez.Caching`

> Comprehensive Microsoft Learn-style technical reference for the public API surface of `EricksonLopez.Caching` and `EricksonLopez.Caching.Redis` (`net10.0`). Every signature, parameter, return type, and failure contract is derived directly from `src/`.

---

## `EricksonLopez.Caching.ICacheProvider.GetAsync<T>`

### 1. Signature
```csharp
Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Unique cache key identifying the entry. | Cannot be `null` (`ArgumentNullException`) | None (required) |
| `cancellationToken` | `CancellationToken` | Token observed prior to lookup. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<T?>>` — Returns `Result<T?>.Success(value)` on a cache hit, or `Result<T?>.Success(default)` on a cache miss. Infrastructure failures (when `FailOpen` is `false`) return `Result<T?>.Failure(Error)`.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException` (`key` is `null`), `ArgumentException` (`RedisCacheProvider` reserved prefixes/suffixes), `ObjectDisposedException` (provider disposed), `OperationCanceledException` (`cancellationToken` cancelled), `InvalidOperationException` (`TenantPartitionedCacheProvider` missing tenant).
- **Functional Failures**: `Cache.Redis.ConnectionFailed`, `Cache.Redis.DeserializationFailed`, `Cache.Hybrid.GetFailed`. A cache miss is never a failure.

### 5. Remarks
Thread-safe across all built-in providers. `MemoryCacheProvider` inspects stored `null` entries using `entry.Value is null && default(T) is null` so querying a stored `null` as a non-nullable value type returns a miss rather than a fabricated default struct.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.GetAsyncBasic;

public static class Example
{
    public static async Task<string?> ReadAsync(ICacheProvider cache)
    {
        Result<string?> result = await cache.GetAsync<string>("product:42");
        return result.IsSuccess ? result.Value : null;
    }
}
```

### 7. Advanced Example
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.GetAsyncAdvanced;

public static class Example
{
    public static async Task<Result<int?>> ReadNullableStructAsync(ICacheProvider cache, CancellationToken ct)
    {
        await cache.SetAsync<int?>("counter:nullable", null, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)), ct);
        return await cache.GetAsync<int?>("counter:nullable", ct);
    }
}
```

### 8. Best Practices
- Check `result.IsSuccess && result.Value is not null` for reference types, or combine with `ExistsAsync` when `null` is a valid cached sentinel.

### 9. Performance Profile
- `MemoryCacheProvider`: ~60 ns, ~88 B allocated on hit (single `ConcurrentDictionary` lookup + `Task.FromResult`).
- `RedisCacheProvider`: 1 Redis `STRING GET` round-trip plus UTF-8 `System.Text.Json` deserialization.

### 10. Common Errors
- Treating `result.IsFailure` as a cache miss check; misses always yield `result.IsSuccess == true` and `result.Value == default`.

### 11. When to Use
Use when inspecting cache state without computing or populating a value on a miss.

### 12. When NOT to Use
Do not use `GetAsync` followed by `SetAsync` on hot read paths; use `GetOrCreateAsync` for single-flight stampede protection.

---

## `EricksonLopez.Caching.ICacheProvider.GetOrCreateAsync<T>`

### 1. Signature
```csharp
Task<Result<T>> GetOrCreateAsync<T>(
    string key,
    Func<CancellationToken, Task<T>> factory,
    CacheEntryOptions? options = null,
    CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Unique cache key. | Cannot be `null` | None (required) |
| `factory` | `Func<CancellationToken, Task<T>>` | Async factory invoked once on a cache miss (single-flight). | Cannot be `null` | None (required) |
| `options` | `CacheEntryOptions?` | Optional expiration, fail-safe stale window, and tags (`HybridCacheEntryOptions` for tiered L1/L2 TTLs). | Optional; may be `null` | `null` |
| `cancellationToken` | `CancellationToken` | Caller cancellation token propagated cleanly. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<T>>` — Contains the cached, promoted, newly computed, or fail-safe stale value.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException` (`key` or `factory` null), `OperationCanceledException` (propagated without swallowing), `ObjectDisposedException`.
- **Functional Failures**: `Cache.Memory.FactoryFailed`, `Cache.Redis.FactoryFailed`, `Cache.Hybrid.FactoryFailed` when factory throws and no valid `FailSafeMaxStale` entry exists.

### 5. Remarks
Implements single-flight coalescing via reference-counted `LockHolder` semaphores in `MemoryCacheProvider` and local coalescing + Redis `SETNX` token leases in `RedisCacheProvider`. In `MemoryCacheProvider`, an impatient leader cancelling its token detaches completion to surviving followers (`CompleteDeferredFlightAsync`).

### 6. Basic Example
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.GetOrCreateBasic;

public static class Example
{
    public static Task<Result<string>> LoadAsync(ICacheProvider cache, CancellationToken ct) =>
        cache.GetOrCreateAsync(
            "catalog:featured",
            async token => { await Task.Delay(5, token); return "Featured"; },
            CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)),
            ct);
}
```

### 7. Advanced Example
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.GetOrCreateAdvanced;

public static class Example
{
    public static Task<Result<string>> LoadWithFailSafeAsync(ICacheProvider cache, CancellationToken ct) =>
        cache.GetOrCreateAsync(
            "fx:rates",
            async token => { await Task.Delay(5, token); return "1.08"; },
            CacheEntryOptions.FromAbsoluteWithFailSafe(TimeSpan.FromMinutes(2), TimeSpan.FromHours(1)),
            ct);
}
```

### 8. Best Practices
- Forward the `CancellationToken` parameter passed into `factory` to downstream I/O calls.
- Configure `HybridCacheEntryOptions` when running behind `HybridCacheProvider` or `MicrosoftHybridCacheProvider`.

### 9. Performance Profile
- `MemoryCacheProvider` hit: ~56 ns, ~104 B allocated; zero lock contention on fast-path reads.
- Under 100 concurrent misses, executes `factory` exactly once.

### 10. Common Errors
- Returning `CancellationToken.None` inside the factory lambda ignores cancellation timeouts.

### 11. When to Use
Use as the default read-through primitive on all concurrent cache-aside paths.

### 12. When NOT to Use
Do not use for write-only seeding (`SetAsync`) or presence checks without loading (`ExistsAsync`).

---

## `EricksonLopez.Caching.ICacheProvider.SetAsync<T>`

### 1. Signature
```csharp
Task<Result<bool>> SetAsync<T>(
    string key,
    T value,
    CacheEntryOptions? options = null,
    CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Unique cache key. | Cannot be `null` | None (required) |
| `value` | `T` | Value to cache (may be `null` for reference/nullable types). | Must satisfy contract type and state invariants | None (required) |
| `options` | `CacheEntryOptions?` | Optional expiration, fail-safe stale window, and tags. | Optional; may be `null` | `null` |
| `cancellationToken` | `CancellationToken` | Cancellation token checked prior to execution. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `Success(true)` when persisted to at least L1 or L2 (`HybridCacheProvider` writes L2 first and degrades gracefully on L2 write faults).

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `ArgumentException` (reserved Redis affixes), `ObjectDisposedException`, `OperationCanceledException`.
- **Functional Failures**: `Cache.Redis.SerializationFailed`, `Cache.Redis.ConnectionFailed`, `Cache.Hybrid.SetFailed`.

### 5. Remarks
In `MemoryCacheProvider`, triggers `CompactIfNeeded()` when `MaxCapacity` is reached and updates `_entries` + bidirectional tag indices atomically under 64 striped key locks.

### 6. Basic Example
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.SetAsyncBasic;

public static class Example
{
    public static async Task<bool> StoreAsync(ICacheProvider cache)
    {
        var res = await cache.SetAsync("user:1", "Alice", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(15)));
        return res.IsSuccess && res.Value;
    }
}
```

### 7. Advanced Example
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.SetAsyncAdvanced;

public static class Example
{
    public static Task StoreTieredAsync(ICacheProvider hybridCache, CancellationToken ct)
    {
        var opts = new HybridCacheEntryOptions
        {
            LocalCacheDuration = TimeSpan.FromSeconds(30),
            DistributedCacheDuration = TimeSpan.FromHours(2),
            Tags = ["catalog", "featured"]
        };
        return hybridCache.SetAsync("catalog:top", "TopList", opts, ct);
    }
}
```

### 8. Best Practices
- Always attach an explicit TTL or configure `MemoryCacheOptions.DefaultAbsoluteExpiration` / `RedisCacheOptions.DefaultAbsoluteExpiration`.

### 9. Performance Profile
- `MemoryCacheProvider`: `O(1)` concurrent dictionary write + `O(tags)` striped index update.
- `RedisCacheProvider`: UTF-8 serialization + Redis `SET` + optional `:__sliding` and tag metadata commands.

### 10. Common Errors
- Overwriting a key without tags clears previously attached tags on that key.

### 11. When to Use
Use for cache warm-up or write-through updates after a confirmed mutation.

### 12. When NOT to Use
Do not use `SetAsync` for lazy population under concurrency; prefer `GetOrCreateAsync`.

---

## `EricksonLopez.Caching.ICacheProvider.RemoveAsync`

### 1. Signature
```csharp
Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Cache key to evict. | Cannot be `null` | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `true` if the entry existed and was removed; `false` if not present. `HybridCacheProvider` defaults `failOpenOnRemoval` to `false` and propagates L2 removal errors.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `ArgumentException` (reserved Redis key affixes), `ObjectDisposedException`, `OperationCanceledException`.
- **Functional Failures**: `Cache.Hybrid.L2RemovalFailed`, `Cache.Redis.ConnectionFailed`, `Cache.Hybrid.RemoveFailed`.

### 5. Remarks
Cleans up associated tag sets and `:__sliding` metadata in both `MemoryCacheProvider` and `RedisCacheProvider`.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.RemoveAsyncBasic;

public static class Example
{
    public static async Task<bool> EvictAsync(ICacheProvider cache)
    {
        var removed = await cache.RemoveAsync("user:1");
        return removed.IsSuccess && removed.Value;
    }
}
```

### 7. Advanced Example
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.RemoveAsyncAdvanced;

public static class Example
{
    public static async Task<Result<bool>> StrictRemoveAsync(HybridCacheProvider hybrid, string key, CancellationToken ct) =>
        await hybrid.RemoveAsync(key, ct);
}
```

### 8. Best Practices
- Inspect `result.IsFailure` on distributed or fail-closed hybrid providers so failed invalidations can be retried or alerted.

### 9. Performance Profile
- `MemoryCacheProvider`: `O(1)` striped removal + `O(tags)` index cleanup.
- `RedisCacheProvider`: `DEL` of key, `:__sliding`, and tag membership cleanup.

### 10. Common Errors
- Assuming `Result.Success(false)` indicates an error; `false` means the key was already absent.

### 11. When to Use
Use to evict a single known cache key after a mutation.

### 12. When NOT to Use
Do not loop `RemoveAsync` over hundreds of keys; use `RemoveManyAsync`, `RemoveByPrefixAsync`, or `RemoveByTagAsync`.

---

## `EricksonLopez.Caching.ICacheProvider.RemoveByPrefixAsync`

### 1. Signature
```csharp
Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `prefix` | `string` | Non-null, non-empty, non-whitespace key prefix (`ArgumentException.ThrowIfNullOrWhiteSpace`). | Non-null, non-empty, non-whitespace key prefix (`ArgumentException.ThrowIfNullOrWhiteSpace`) | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `Success(true)` on completion (even if zero keys matched), or `Failure(Error)` on L2 failure.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentException` (null/empty/whitespace `prefix`), `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Hybrid.L2PrefixRemovalFailed`, `Cache.Redis.ConnectionFailed`, `Cache.Hybrid.PrefixRemoveFailed`.

### 5. Remarks
`RedisCacheProvider` escapes Redis glob metacharacters (`\`, `*`, `?`, `[`, `]`) and executes non-blocking Lua `SCAN` + `UNLINK` on standalone Redis or endpoint-aware `KeysAsync` + `KeyDeleteAsync` on clusters. `MicrosoftHybridCacheProvider` evicts tracked keys (capped at 16,384) and removes tenant root namespace tags when applicable.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.RemoveByPrefixBasic;

public static class Example
{
    public static Task EvictOrdersAsync(ICacheProvider cache) =>
        cache.RemoveByPrefixAsync("orders:");
}
```

### 7. Advanced Example
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.RemoveByPrefixAdvanced;

public static class Example
{
    public static Task<Result<bool>> EvictTenantSubsystemAsync(TenantPartitionedCacheProvider tenantCache, CancellationToken ct) =>
        tenantCache.RemoveByPrefixAsync("catalog:pricing:", ct);
}
```

### 8. Best Practices
- End prefixes with a colon (`"orders:"`) so `"orders:"` never collides with `"orders-archive:"`.

### 9. Performance Profile
- `MemoryCacheProvider`: `O(N)` streaming dictionary scan with zero LOH key-list allocations.
- `RedisCacheProvider`: Cursor-based `SCAN` (`COUNT 250`) + non-blocking `UNLINK`.

### 10. Common Errors
- Passing `""` or `"   "`, which throws `ArgumentException` by design to prevent accidental full-cache wipeouts.

### 11. When to Use
Use when evicting a hierarchical keyspace subtree such as a tenant or bounded module.

### 12. When NOT to Use
Do not use for cross-cutting projections that do not share a common prefix; use `ITaggedCacheProvider.RemoveByTagAsync`.

---

## `EricksonLopez.Caching.ICacheProvider.ExistsAsync`

### 1. Signature
```csharp
Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Unique cache key. | Cannot be `null` | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `true` if a non-expired entry exists; otherwise `false`.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `ArgumentException` (reserved Redis affixes), `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Redis.ConnectionFailed` (unless `FailOpen = true`), `Cache.Hybrid.ExistsFailed`.

### 5. Remarks
Does not deserialize payloads and does not trigger fail-safe stale fallback. In `MicrosoftHybridCacheProvider`, probes optional `IMemoryCache` / `IDistributedCache` or tracked key set.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.ExistsBasic;

public static class Example
{
    public static async Task<bool> IsCachedAsync(ICacheProvider cache) =>
        (await cache.ExistsAsync("product:42")).Value;
}
```

### 7. Advanced Example
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.ExistsAdvanced;

public static class Example
{
    public static async Task<bool> CheckHybridPresenceAsync(HybridCacheProvider hybrid, string key, CancellationToken ct)
    {
        var exists = await hybrid.ExistsAsync(key, ct);
        return exists.IsSuccess && exists.Value;
    }
}
```

### 8. Best Practices
- Use `ExistsAsync` when only presence matters, avoiding payload deserialization cost.

### 9. Performance Profile
- `MemoryCacheProvider`: `O(1)` lookup without value extraction or `LastAccessedAt` mutation.
- `RedisCacheProvider`: Single `EXISTS` command.

### 10. Common Errors
- Assuming an entry present during `ExistsAsync` cannot expire before a subsequent `GetAsync` call.

### 11. When to Use
Use for lightweight sentinel checks or distinguishing cached `null` from a cache miss.

### 12. When NOT to Use
Do not call `ExistsAsync` before `GetOrCreateAsync`; `GetOrCreateAsync` already performs fast-path lookup.

---

## `EricksonLopez.Caching.ICacheProvider.GetManyAsync<T>`

### 1. Signature
```csharp
Task<Result<IReadOnlyDictionary<string, T>>> GetManyAsync<T>(
    IEnumerable<string> keys,
    CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `keys` | `IEnumerable<string>` | Collection of keys to fetch. Null/empty key elements are skipped. | Cannot be `null` | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<IReadOnlyDictionary<string, T>>>` — Read-only dictionary containing only cache hits.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException` (`keys` null), `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Redis.DeserializationFailed`, `Cache.Redis.ConnectionFailed` (unless `FailOpen = true`).

### 5. Remarks
`RedisCacheProvider` issues a single `MGET` (`StringGetAsync(RedisKey[])`), refreshes sliding metadata on hits, and `HybridCacheProvider` resolves L1 hits first, fetches only missing keys from L2, and promotes L2 hits to L1 with `_promotionOptions`.

### 6. Basic Example
```csharp
using System.Collections.Generic;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.GetManyBasic;

public static class Example
{
    public static async Task<IReadOnlyDictionary<string, string>> LoadBatchAsync(ICacheProvider cache)
    {
        Result<IReadOnlyDictionary<string, string>> res = await cache.GetManyAsync<string>(["k:1", "k:2"]);
        return res.IsSuccess ? res.Value : new Dictionary<string, string>();
    }
}
```

### 7. Advanced Example
```csharp
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.GetManyAdvanced;

public static class Example
{
    public static Task<Result<IReadOnlyDictionary<string, string>>> LoadTenantBatchAsync(
        TenantPartitionedCacheProvider tenantCache,
        IEnumerable<string> keys,
        CancellationToken ct) =>
        tenantCache.GetManyAsync<string>(keys, ct);
}
```

### 8. Best Practices
- Pass deduplicated key lists when querying Redis so `MGET` payloads remain minimal.

### 9. Performance Profile
- `MemoryCacheProvider`: `O(K)` dictionary lookups.
- `RedisCacheProvider`: 1 `MGET` round-trip for `K` keys.

### 10. Common Errors
- Indexing directly into `result.Value[key]` without checking `TryGetValue`; absent keys are omitted from the dictionary.

### 11. When to Use
Use when hydrating lists or search result pages by ID.

### 12. When NOT to Use
Do not use when each missing key needs an independent factory computation; use `GetOrCreateAsync`.

---

## `EricksonLopez.Caching.ICacheProvider.SetManyAsync<T>`

### 1. Signature
```csharp
Task<Result<bool>> SetManyAsync<T>(
    IEnumerable<KeyValuePair<string, T>> items,
    CacheEntryOptions? options = null,
    CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `items` | `IEnumerable<KeyValuePair<string, T>>` | Key-value pairs to cache. | Cannot be `null` | None (required) |
| `options` | `CacheEntryOptions?` | Shared expiration and tag options applied to all entries. | Optional; may be `null` | `null` |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `true` if batch writes succeeded.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: Propagates `SetAsync` failures on the DIM or returns `Cache.Redis.*` / `Cache.Hybrid.*` errors.

### 5. Remarks
Validates every key upfront in `RedisCacheProvider` and `TenantPartitionedCacheProvider` before mutating state.

### 6. Basic Example
```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.SetManyBasic;

public static class Example
{
    public static Task WarmAsync(ICacheProvider cache)
    {
        var items = new Dictionary<string, string> { ["k:1"] = "A", ["k:2"] = "B" };
        return cache.SetManyAsync(items, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));
    }
}
```

### 7. Advanced Example
```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.SetManyAdvanced;

public static class Example
{
    public static Task<Result<bool>> WarmHybridAsync(
        HybridCacheProvider hybrid,
        IReadOnlyDictionary<string, string> batch,
        CancellationToken ct) =>
        hybrid.SetManyAsync(batch, HybridCacheEntryOptions.FromDurations(TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)), ct);
}
```

### 8. Best Practices
- Supply finite `AbsoluteExpirationRelativeToNow` options when preloading large batches into bounded memory caches.

### 9. Performance Profile
- `O(K)` writes with shared `CacheEntryOptions` allocation.

### 10. Common Errors
- Passing `null` keys inside pairs to `TenantPartitionedCacheProvider` or `RedisCacheProvider` throws `ArgumentNullException`.

### 11. When to Use
Use for application startup cache warming and batch hydration after bulk SQL queries.

### 12. When NOT to Use
Do not use when entries require distinct per-key TTLs or tags.

---

## `EricksonLopez.Caching.ICacheProvider.RemoveManyAsync`

### 1. Signature
```csharp
Task<Result<long>> RemoveManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `keys` | `IEnumerable<string>` | Keys to evict. | Cannot be `null` | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<long>>` — Count of entries actually deleted.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Hybrid.L2RemovalFailed`, `Cache.Redis.ConnectionFailed`.

### 5. Remarks
`RedisCacheProvider` cleans tag indices and issues a bulk `KeyDeleteAsync(RedisKey[])`. `MicrosoftHybridCacheProvider` removes keys via `HybridCache.RemoveAsync(IEnumerable<string>)`.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.RemoveManyBasic;

public static class Example
{
    public static async Task<long> PurgeAsync(ICacheProvider cache) =>
        (await cache.RemoveManyAsync(["k:1", "k:2"])).Value;
}
```

### 7. Advanced Example
```csharp
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.RemoveManyAdvanced;

public static class Example
{
    public static Task<Result<long>> PurgeBatchAsync(ICacheProvider cache, IReadOnlyList<string> keys, CancellationToken ct) =>
        cache.RemoveManyAsync(keys, ct);
}
```

### 8. Best Practices
- Prefer `RemoveManyAsync` over repeated `RemoveAsync` calls when evicting known key batches.

### 9. Performance Profile
- `MemoryCacheProvider`: `O(K)` striped evictions.
- `RedisCacheProvider`: Single multi-key `DEL` command plus metadata cleanup.

### 10. Common Errors
- Assuming the returned `long` equals `keys.Count()` when some keys had already expired.

### 11. When to Use
Use when evicting an explicit list of known keys.

### 12. When NOT to Use
Use `RemoveByTagAsync` or `RemoveByPrefixAsync` when keys are not enumerated upfront.

---

## `EricksonLopez.Caching.ICacheProvider.ExpireAsync`

### 1. Signature
```csharp
Task<Result<bool>> ExpireAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Unique cache key. | Cannot be `null` | None (required) |
| `timeToLive` | `TimeSpan` | New TTL relative to now (`0 < timeToLive <= CacheEntryOptions.MaxAllowedDuration`). | New TTL relative to now (`0 < timeToLive <= CacheEntryOptions.MaxAllowedDuration`) | `0 < timeToLive <= CacheEntryOptions.MaxAllowedDuration` |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `true` if the active entry's expiration was updated; `false` if absent or expired; `Failure(Cache.InvalidTimeToLive)` if `timeToLive` is out of bounds.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.InvalidTimeToLive` (`timeToLive <= 0` or `> 3650` days), `Cache.Redis.ConnectionFailed`.

### 5. Remarks
In `RedisCacheProvider`, replaces any prior `:__sliding` metadata with a fixed `KeyExpireAsync` TTL.

### 6. Basic Example
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.ExpireBasic;

public static class Example
{
    public static Task ExtendAsync(ICacheProvider cache) =>
        cache.ExpireAsync("session:42", TimeSpan.FromMinutes(30));
}
```

### 7. Advanced Example
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.ExpireAdvanced;

public static class Example
{
    public static async Task<bool> TryUpdateTtlAsync(ICacheProvider cache, string key, TimeSpan ttl, CancellationToken ct)
    {
        Result<bool> res = await cache.ExpireAsync(key, ttl, ct);
        return res.IsSuccess && res.Value;
    }
}
```

### 8. Best Practices
- Validate user-derived TTLs before calling `ExpireAsync` or inspect `Cache.InvalidTimeToLive`.

### 9. Performance Profile
- `O(1)` atomic expiration update in `MemoryCacheEntry` and `EXPIRE` in Redis.

### 10. Common Errors
- Expecting `ExpireAsync` to create a key that does not exist; it only updates active entries.

### 11. When to Use
Use when dynamically extending or shortening the remaining lifetime of an existing entry.

### 12. When NOT to Use
Do not use on `MicrosoftHybridCacheProvider` (not supported by upstream `HybridCache`; falls back to DIM returning `Success(false)`).

---

## `EricksonLopez.Caching.ICacheProvider.RefreshAsync`

### 1. Signature
```csharp
Task<Result<bool>> RefreshAsync(string key, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Unique cache key. | Cannot be `null` | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `true` if the entry exists and was refreshed; `false` if absent/expired.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Redis.ConnectionFailed`.

### 5. Remarks
Updates `LastAccessedAt` in `MemoryCacheProvider` without deserializing the value. In `RedisCacheProvider`, refreshes sliding TTL up to any `:__sliding` `;abs_ticks:` deadline and monotonically extends associated `tag:{tag}` TTLs, while leaving non-sliding TTLs untouched.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.RefreshBasic;

public static class Example
{
    public static Task TouchSessionAsync(ICacheProvider cache) =>
        cache.RefreshAsync("session:42");
}
```

### 7. Advanced Example
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.RefreshAdvanced;

public static class Example
{
    public static async Task<bool> KeepAliveAsync(HybridCacheProvider hybrid, string key, CancellationToken ct) =>
        (await hybrid.RefreshAsync(key, ct)).Value;
}
```

### 8. Best Practices
- Combine `SlidingExpiration` with `AbsoluteExpirationRelativeToNow` so frequently refreshed entries still have a hard ceiling.

### 9. Performance Profile
- `O(1)` in-memory timestamp exchange without payload extraction.

### 10. Common Errors
- Calling `RefreshAsync` expecting it to extend a fixed-absolute entry in Redis; non-sliding entries only report existence without changing TTL.

### 11. When to Use
Use for sliding session/token keep-alive pings when the payload itself is not needed.

### 12. When NOT to Use
Do not use when you already need the cached value; `GetAsync` refreshes sliding TTL automatically on hit.

---

## `EricksonLopez.Caching.ITaggedCacheProvider.SetWithTagsAsync<T>`

### 1. Signature
```csharp
Task<Result<bool>> SetWithTagsAsync<T>(
    string key,
    T value,
    IEnumerable<string> tags,
    CacheEntryOptions? options = null,
    CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `key` | `string` | Unique cache key. | Cannot be `null` | None (required) |
| `value` | `T` | Value to cache. | Must satisfy contract type and state invariants | None (required) |
| `tags` | `IEnumerable<string>` | Semantic tags to attach (merged with `options.Tags` without mutating caller's options). | Cannot be `null` | None (required) |
| `options` | `CacheEntryOptions?` | Optional expiration and fail-safe options. | Optional; may be `null` | `null` |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `true` if stored with tag associations.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException` (`key` or `tags` null), `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Redis.SerializationFailed`, `Cache.Redis.ConnectionFailed`, `Cache.Hybrid.TagSetFailed`.

### 5. Remarks
Blank/whitespace tags in the sequence are filtered out. `TenantPartitionedCacheProvider` automatically scopes every tag to `tenant:{escapedTenantId}:tag:{tag}`.

### 6. Basic Example
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.SetWithTagsBasic;

public static class Example
{
    public static Task StoreTaggedAsync(ITaggedCacheProvider cache) =>
        cache.SetWithTagsAsync("product:42", "Keyboard", ["catalog", "product:42"], CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1)));
}
```

### 7. Advanced Example
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.SetWithTagsAdvanced;

public static class Example
{
    public static Task StoreHybridTaggedAsync(MicrosoftHybridCacheProvider cache, CancellationToken ct) =>
        cache.SetWithTagsAsync(
            "order:99:summary",
            "Order99",
            ["orders", "customer:7"],
            HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(30)),
            ct);
}
```

### 8. Best Practices
- Share deterministic tag naming conventions (`"{aggregate}:{id}"`) between producers and `ICacheInvalidator` consumers.

### 9. Performance Profile
- `MemoryCacheProvider`: `O(tags)` striped index updates.
- `RedisCacheProvider`: `SADD` per tag + `EXPIRE` monotonic TTL alignment.

### 10. Common Errors
- Passing `tags: null` throws `ArgumentNullException`; pass `SetAsync` instead when no tags are needed.

### 11. When to Use
Use whenever a cached entry represents a projection that must be invalidated alongside related keys.

### 12. When NOT to Use
Do not attach thousands of distinct tags to a single key; keep tag cardinality bounded per entry.

---

## `EricksonLopez.Caching.ITaggedCacheProvider.RemoveByTagAsync`

### 1. Signature
```csharp
Task<Result<bool>> RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `tag` | `string` | Non-null, non-empty, non-whitespace tag identifier (`ArgumentException.ThrowIfNullOrWhiteSpace`). | Non-null, non-empty, non-whitespace tag identifier (`ArgumentException.ThrowIfNullOrWhiteSpace`) | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — Indicates whether the tag invalidation succeeded (`true` if matching entries existed/evicted on Memory/Redis, or `true` via `MicrosoftHybridCacheProvider`).

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentException` (null/empty/whitespace `tag`), `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Hybrid.L2TagRemovalFailed`, `Cache.Redis.ConnectionFailed`, `Cache.Hybrid.TagRemoveFailed`.

### 5. Remarks
`RedisCacheProvider` executes atomic `TagDeletionLuaScript` (`SMEMBERS` + `SISMEMBER` verification + `UNLINK`) on single-node Redis and Cluster-safe `DeleteByTagClusterSafeAsync` across multiple endpoints.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.RemoveByTagBasic;

public static class Example
{
    public static Task PurgeTagAsync(ITaggedCacheProvider cache) =>
        cache.RemoveByTagAsync("catalog");
}
```

### 7. Advanced Example
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.RemoveByTagAdvanced;

public static class Example
{
    public static Task<Result<bool>> PurgeTenantTagAsync(TenantPartitionedCacheProvider tenantCache, CancellationToken ct) =>
        tenantCache.RemoveByTagAsync("product:42", ct);
}
```

### 8. Best Practices
- Prefer `ICacheInvalidator.InvalidateByTagAsync` in application command handlers to keep handlers decoupled from `ITaggedCacheProvider`.

### 9. Performance Profile
- `O(M)` where `M` is the number of keys currently associated with `tag` (no full keyspace scan).

### 10. Common Errors
- Expecting `RemoveByTagAsync("   ")` to be a no-op; it throws `ArgumentException`.

### 11. When to Use
Use for bulk projection invalidation across unrelated key prefixes.

### 12. When NOT to Use
Do not use when evicting a single known key; `RemoveAsync` is `O(1)`.

---

## `EricksonLopez.Caching.ITaggedCacheProvider.RemoveByTagsAsync`

### 1. Signature
```csharp
Task<Result<bool>> RemoveByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `tags` | `IEnumerable<string>` | Collection of tags to evict. Blank elements are skipped. | Cannot be `null` | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` — `Success(true)` if all non-empty tag removals completed without failure, or `Failure` on provider error.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException` (`tags` null), `OperationCanceledException`, `ObjectDisposedException`.
- **Functional Failures**: `Cache.Hybrid.TagsRemoveFailed`, `Cache.Redis.ConnectionFailed`.

### 5. Remarks
`MicrosoftHybridCacheProvider` batches all distinct tags directly into `HybridCache.RemoveByTagAsync(IEnumerable<string>)`.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.RemoveByTagsBasic;

public static class Example
{
    public static Task PurgeTagsAsync(ITaggedCacheProvider cache) =>
        cache.RemoveByTagsAsync(["catalog", "featured"]);
}
```

### 7. Advanced Example
```csharp
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.RemoveByTagsAdvanced;

public static class Example
{
    public static Task<Result<bool>> PurgeBatchTagsAsync(ITaggedCacheProvider cache, IEnumerable<string> tags, CancellationToken ct) =>
        cache.RemoveByTagsAsync(tags, ct);
}
```

### 8. Best Practices
- Deduplicate large tag lists before calling to avoid duplicate Redis Lua calls on `MemoryCacheProvider` / `RedisCacheProvider`.

### 9. Performance Profile
- `O(T * M)` across `T` tags and `M` keys per tag (`MicrosoftHybridCacheProvider` performs a single upstream call).

### 10. Common Errors
- Passing `null` for `tags` throws `ArgumentNullException`.

### 11. When to Use
Use when a domain mutation invalidates multiple independent entity or category tags simultaneously.

### 12. When NOT to Use
Do not pass a single-element array unnecessarily when `RemoveByTagAsync` suffices.

---

## `EricksonLopez.Caching.ICacheInvalidator` & `CacheInvalidator`

### 1. Signature
```csharp
public interface ICacheInvalidator
{
    Task<Result<bool>> InvalidateAsync(string key, CancellationToken cancellationToken = default);
    Task<Result<long>> InvalidateManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default);
    Task<Result<bool>> InvalidateByPrefixAsync(string prefix, CancellationToken cancellationToken = default);
    Task<Result<bool>> InvalidateByPrefixesAsync(IEnumerable<string> prefixes, CancellationToken cancellationToken = default);
    Task<Result<bool>> InvalidateByTagAsync(string tag, CancellationToken cancellationToken = default);
    Task<Result<bool>> InvalidateByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default);
}

public sealed partial class CacheInvalidator : ICacheInvalidator
{
    public CacheInvalidator(ICacheProvider cacheProvider, ILogger<CacheInvalidator>? logger = null);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `cacheProvider` | `ICacheProvider` | Underlying cache provider. | Cannot be `null` | None (required) |
| `logger` | `ILogger<CacheInvalidator>?` | Optional logger emitting `[LoggerMessage]` debug traces. | Optional; may be `null` | `null` |
| `key` / `prefix` / `tag` | `string` | Validated by `CacheInvalidator` to return `Result.Failure` (`Cache.InvalidKey`, `Cache.InvalidPrefix`, `Cache.InvalidTag`) on blank input. | Non-null reference required (`ArgumentNullException` if `null`) | None (required) |
| `keys` / `prefixes` / `tags` | `IEnumerable<string>` | Collections to invalidate. | Cannot be `null` (`ArgumentNullException`) | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`Task<Result<bool>>` (or `Task<Result<long>>` for `InvalidateManyAsync`).

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException` for null `cacheProvider` or null collection arguments.
- **Functional Failures**: `Cache.InvalidKey`, `Cache.InvalidPrefix`, `Cache.InvalidTag`, `Cache.TagsNotSupported` (if `cacheProvider` does not implement `ITaggedCacheProvider`).

### 5. Remarks
Registered as `Scoped` via `AddCacheInvalidator()` so CQRS command handlers and event consumers remain decoupled from cache storage primitives.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.InvalidatorBasic;

public static class Example
{
    public static async Task InvalidateProductAsync(ICacheInvalidator invalidator)
    {
        await invalidator.InvalidateAsync("product:42");
        await invalidator.InvalidateByTagAsync("product:42");
    }
}
```

### 7. Advanced Example
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;
using Microsoft.Extensions.Logging.Abstractions;

namespace ApiRef.InvalidatorAdvanced;

public static class Example
{
    public static async Task<Result<long>> InvalidateManyWithLoggingAsync(ICacheProvider provider, CancellationToken ct)
    {
        var invalidator = new CacheInvalidator(provider, NullLogger<CacheInvalidator>.Instance);
        await invalidator.InvalidateByPrefixesAsync(["orders:", "invoices:"], ct);
        await invalidator.InvalidateByTagsAsync(["tenant:acme", "billing"], ct);
        return await invalidator.InvalidateManyAsync(["summary:1", "summary:2"], ct);
    }
}
```

### 8. Best Practices
- Always inject `ICacheInvalidator` (not `ICacheProvider`) into write-side command handlers.

### 9. Performance Profile
- Thin delegation layer with zero-allocation compile-time `[LoggerMessage]` logging.

### 10. Common Errors
- Expecting `InvalidateByTagAsync` to succeed against a custom `ICacheProvider` that does not implement `ITaggedCacheProvider`; it returns `Cache.TagsNotSupported`.

### 11. When to Use
Use in all command handlers, domain event listeners, and background workers performing cache eviction.

### 12. When NOT to Use
Do not use when reading or populating cache entries; use `ICacheProvider`.

---

## `EricksonLopez.Caching.ICacheSerializer` & `SystemTextJsonCacheSerializer`

### 1. Signature
```csharp
public interface ICacheSerializer
{
    string Serialize<T>(T value);
    T? Deserialize<T>(string value);
    byte[] SerializeToUtf8Bytes<T>(T value);
    T? DeserializeFromUtf8Bytes<T>(byte[] bytes);
}

public sealed class SystemTextJsonCacheSerializer : ICacheSerializer
{
    public static SystemTextJsonCacheSerializer Default { get; }
    public SystemTextJsonCacheSerializer(JsonSerializerContext context);
    public SystemTextJsonCacheSerializer(JsonSerializerOptions? options = null);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `context` | `JsonSerializerContext` | Source-generated JSON context for 100% reflection-free Native AOT serialization. | Cannot be `null` | None (required) |
| `options` | `JsonSerializerOptions?` | Custom options (JIT / `TypeInfoResolverChain`). | Optional; may be `null` | `null` |
| `value` | `T` / `string` / `byte[]` | Payload to serialize or deserialize. | Must satisfy contract type and state invariants | None (required) |

### 3. Returns
`string`, `byte[]`, or `T?`.

### 4. Exceptions & Failure Contracts
- `ArgumentNullException` if `context` is `null`.
- `InvalidOperationException` if `T` is not registered with `[JsonSerializable(typeof(T))]` on the supplied `JsonSerializerContext`.
- `JsonException` on malformed JSON payloads (caught and converted to `Cache.Redis.DeserializationFailed` by `RedisCacheProvider`).

### 5. Remarks
`RedisCacheProvider` checks `if (_serializer is SystemTextJsonCacheSerializer stj)` to invoke `SerializeToUtf8Bytes` / `DeserializeFromUtf8Bytes` directly without intermediate UTF-16 `string` allocations.

### 6. Basic Example
```csharp
using EricksonLopez.Caching;

namespace ApiRef.SerializerBasic;

public static class Example
{
    public static string? RoundTrip(string input)
    {
        var serializer = SystemTextJsonCacheSerializer.Default;
        var bytes = serializer.SerializeToUtf8Bytes(input);
        return serializer.DeserializeFromUtf8Bytes<string>(bytes);
    }
}
```

### 7. Advanced Example
```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Caching;

namespace ApiRef.SerializerAdvanced;

public sealed record ItemDto(int Id, string Name);

[JsonSerializable(typeof(ItemDto))]
internal sealed partial class ItemJsonContext : JsonSerializerContext { }

public static class Example
{
    public static ItemDto? RoundTripAot(ItemDto item)
    {
        var serializer = new SystemTextJsonCacheSerializer(ItemJsonContext.Default);
        var utf8 = serializer.SerializeToUtf8Bytes(item);
        return serializer.DeserializeFromUtf8Bytes<ItemDto>(utf8);
    }
}
```

### 8. Best Practices
- Always use `new SystemTextJsonCacheSerializer(MyJsonContext.Default)` or `RedisCacheOptions.JsonSerializerContext` in Native AOT applications.

### 9. Performance Profile
- Direct UTF-8 byte serialization avoids UTF-16 string allocation on Redis write/read hot paths.

### 10. Common Errors
- Omitting `[JsonSerializable(typeof(TDto))]` on the `JsonSerializerContext` causes an explicit `InvalidOperationException` at runtime.

### 11. When to Use
Use `SystemTextJsonCacheSerializer` for Redis payloads, or implement `ICacheSerializer` for MessagePack, Protobuf, or AES-GCM encrypted envelopes.

### 12. When NOT to Use
Do not use `SystemTextJsonCacheSerializer.Default` inside `PublishAot=true` builds.

---

## `EricksonLopez.Caching.JsonTypeInfoHybridCacheSerializer<T>` & `SystemTextJsonHybridCacheSerializerFactory`

### 1. Signature
```csharp
public sealed class JsonTypeInfoHybridCacheSerializer<T> : IHybridCacheSerializer<T>
{
    public JsonTypeInfoHybridCacheSerializer(JsonTypeInfo<T> typeInfo);
    public T Deserialize(ReadOnlySequence<byte> source);
    public void Serialize(T value, IBufferWriter<byte> target);
}

public sealed class SystemTextJsonHybridCacheSerializerFactory : IHybridCacheSerializerFactory
{
    public SystemTextJsonHybridCacheSerializerFactory(JsonSerializerContext context);
    public bool TryCreateSerializer<T>([NotNullWhen(true)] out IHybridCacheSerializer<T>? serializer);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `typeInfo` | `JsonTypeInfo<T>` | Source-generated type metadata. | Cannot be `null` | None (required) |
| `context` | `JsonSerializerContext` | Source-generated context queried by `TryCreateSerializer<T>`. | Cannot be `null` | None (required) |
| `source` | `ReadOnlySequence<byte>` | Pooled UTF-8 input buffer. | Must satisfy contract type and state invariants | None (required) |
| `target` | `IBufferWriter<byte>` | Output buffer writer. | Cannot be `null` | None (required) |

### 3. Returns
`Deserialize` returns `T`; `TryCreateSerializer<T>` returns `true` when `T` is registered on `context`, otherwise `false` (`serializer = null`).

### 4. Exceptions & Failure Contracts
- `ArgumentNullException` when `typeInfo`, `context`, or `target` is `null`.

### 5. Remarks
Zero-reflection Native AOT bridge automatically wired when `AddMicrosoftHybridCache(..., jsonSerializerContext: ...)` is called.

### 6. Basic Example
```csharp
using System.Buffers;
using System.Text.Json.Serialization;
using EricksonLopez.Caching;

namespace ApiRef.HybridSerializerBasic;

public sealed record SkuDto(string Code);

[JsonSerializable(typeof(SkuDto))]
internal sealed partial class SkuJsonContext : JsonSerializerContext { }

public static class Example
{
    public static SkuDto RoundTrip()
    {
        var serializer = new JsonTypeInfoHybridCacheSerializer<SkuDto>(SkuJsonContext.Default.SkuDto);
        var buffer = new ArrayBufferWriter<byte>(64);
        serializer.Serialize(new SkuDto("SKU-1"), buffer);
        return serializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory));
    }
}
```

### 7. Advanced Example
```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Caching;
using Microsoft.Extensions.Caching.Hybrid;

namespace ApiRef.HybridSerializerAdvanced;

public sealed record PriceDto(decimal Amount);

[JsonSerializable(typeof(PriceDto))]
internal sealed partial class PriceJsonContext : JsonSerializerContext { }

public static class Example
{
    public static bool ResolveSerializer(out IHybridCacheSerializer<PriceDto>? serializer)
    {
        var factory = new SystemTextJsonHybridCacheSerializerFactory(PriceJsonContext.Default);
        return factory.TryCreateSerializer(out serializer);
    }
}
```

### 8. Best Practices
- Register every DTO cached with `MicrosoftHybridCacheProvider` in a `JsonSerializerContext` passed to `AddMicrosoftHybridCache`.

### 9. Performance Profile
- ~267 ns, ~288 B allocated per round-trip with pooled `IBufferWriter<byte>` and `Utf8JsonReader`/`Utf8JsonWriter`.

### 10. Common Errors
- Assuming `TryCreateSerializer<T>` throws on unregistered types; it returns `false` so other registered `IHybridCacheSerializerFactory` instances can participate in the chain.

### 11. When to Use
Use with `Microsoft.Extensions.Caching.Hybrid.HybridCache` and `MicrosoftHybridCacheProvider` under Native AOT.

### 12. When NOT to Use
Use `SystemTextJsonCacheSerializer` instead when configuring `RedisCacheProvider` directly.

---

## `EricksonLopez.Caching.CacheEntryOptions` & `HybridCacheEntryOptions`

### 1. Signature
```csharp
public class CacheEntryOptions
{
    public static readonly TimeSpan MaxAllowedDuration; // 3650 days
    public TimeSpan? AbsoluteExpirationRelativeToNow { get; set; }
    public TimeSpan? SlidingExpiration { get; set; }
    public TimeSpan? FailSafeMaxStale { get; set; }
    public IReadOnlyCollection<string>? Tags { get; set; }

    public static CacheEntryOptions FromAbsolute(TimeSpan duration);
    public static CacheEntryOptions FromSliding(TimeSpan duration);
    public static CacheEntryOptions FromAbsoluteWithFailSafe(TimeSpan duration, TimeSpan maxStale);
    protected internal static void ValidateDuration(TimeSpan duration, string paramName);
}

public sealed class HybridCacheEntryOptions : CacheEntryOptions
{
    public TimeSpan? LocalCacheDuration { get; set; }
    public TimeSpan? DistributedCacheDuration { get; set; }
    public static HybridCacheEntryOptions FromDurations(TimeSpan localDuration, TimeSpan distributedDuration);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `duration` / `maxStale` | `TimeSpan` | Must satisfy `TimeSpan.Zero < value <= MaxAllowedDuration` (`3650` days). | Must satisfy `TimeSpan.Zero < value <= MaxAllowedDuration` (`3650` days) | None (required) |
| `localDuration` / `distributedDuration` | `TimeSpan` | Independent L1 and L2 TTL durations. | Must satisfy method domain range / non-empty invariants | None (required) |
| `paramName` | `string` | Parameter name reported by `ArgumentOutOfRangeException`. | Non-null reference required (`ArgumentNullException` if `null`) | None (required) |

### 3. Returns
Configured `CacheEntryOptions` or `HybridCacheEntryOptions` instances.

### 4. Exceptions & Failure Contracts
- `ArgumentOutOfRangeException` thrown eagerly in property setters and factory methods when any duration is `<= TimeSpan.Zero` or `> MaxAllowedDuration`.

### 5. Remarks
`HybridCacheProvider.SplitTierOptions` maps `LocalCacheDuration` to L1 and `DistributedCacheDuration` to L2, falling back to `AbsoluteExpirationRelativeToNow`.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Caching;

namespace ApiRef.EntryOptionsBasic;

public static class Example
{
    public static CacheEntryOptions Build() =>
        CacheEntryOptions.FromAbsoluteWithFailSafe(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
}
```

### 7. Advanced Example
```csharp
using System;
using EricksonLopez.Caching;

namespace ApiRef.EntryOptionsAdvanced;

public static class Example
{
    public static HybridCacheEntryOptions BuildTiered() =>
        new()
        {
            LocalCacheDuration = TimeSpan.FromSeconds(30),
            DistributedCacheDuration = TimeSpan.FromHours(2),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(2),
            FailSafeMaxStale = TimeSpan.FromHours(4),
            Tags = ["catalog", "pricing"]
        };
}
```

### 8. Best Practices
- Keep `LocalCacheDuration <= DistributedCacheDuration` when using `HybridCacheEntryOptions`.

### 9. Performance Profile
- Lightweight class instances; validated eagerly at property assignment.

### 10. Common Errors
- Passing `TimeSpan.Zero` to bypass caching; call `RemoveAsync` instead or skip `SetAsync`.

### 11. When to Use
Use on all `SetAsync`, `SetWithTagsAsync`, `SetManyAsync`, and `GetOrCreateAsync` calls needing explicit TTL, fail-safe, or tags.

### 12. When NOT to Use
Pass `null` when provider-level defaults (`MemoryCacheOptions.DefaultAbsoluteExpiration` / `RedisCacheOptions.DefaultAbsoluteExpiration`) are desired.

---

## `EricksonLopez.Caching.MemoryCacheOptions` & `MemoryCacheProvider`

### 1. Signature
```csharp
public sealed class MemoryCacheOptions
{
    public int? MaxCapacity { get; set; }
    public TimeSpan? ExpirationScanFrequency { get; set; }
    public TimeSpan? DefaultAbsoluteExpiration { get; set; }
    public double CompactPercentage { get; set; } // default 0.25, range [0.05, 0.50]
}

public sealed class MemoryCacheProvider : ITaggedCacheProvider, IDisposable
{
    public MemoryCacheProvider(TimeProvider? timeProvider = null);
    public MemoryCacheProvider(IOptions<MemoryCacheOptions>? options, TimeProvider? timeProvider = null);
    public MemoryCacheProvider(MemoryCacheOptions? options, TimeProvider? timeProvider = null);
    public int RemoveExpiredEntries();
    public void Dispose();
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `options` | `MemoryCacheOptions?` / `IOptions<MemoryCacheOptions>?` | Capacity, scan frequency, default TTL, and compaction settings. | Optional; may be `null` | None (required) |
| `timeProvider` | `TimeProvider?` | Optional time abstraction (`FakeTimeProvider` for deterministic tests). | Optional; may be `null` | `null` |

### 3. Returns
`RemoveExpiredEntries()` returns `int` count of evicted entries; `Dispose()` returns `void`.

### 4. Exceptions & Failure Contracts
- `ArgumentOutOfRangeException` on `MaxCapacity <= 0`, `ExpirationScanFrequency <= TimeSpan.Zero`, `DefaultAbsoluteExpiration <= 0` or `> MaxAllowedDuration`, or `CompactPercentage` outside `[0.05, 0.50]` / `NaN`.
- `ObjectDisposedException` on all operations invoked after `Dispose()`.

### 5. Remarks
`ExpirationScanFrequency` creates a background `ITimer` under `ExecutionContext.SuppressFlow()`.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Caching;

namespace ApiRef.MemoryProviderBasic;

public static class Example
{
    public static MemoryCacheProvider CreateBounded() =>
        new(new MemoryCacheOptions
        {
            MaxCapacity = 10_000,
            DefaultAbsoluteExpiration = TimeSpan.FromMinutes(15),
            CompactPercentage = 0.20
        });
}
```

### 7. Advanced Example
```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.MemoryProviderAdvanced;

public static class Example
{
    public static async Task<int> SweepManuallyAsync()
    {
        using var cache = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 1000 }, TimeProvider.System);
        await cache.SetAsync("short", "v", CacheEntryOptions.FromAbsolute(TimeSpan.FromMilliseconds(1)));
        await Task.Delay(15);
        return cache.RemoveExpiredEntries();
    }
}
```

### 8. Best Practices
- Always set `MaxCapacity` in production services and register `MemoryCacheProvider` as a singleton.

### 9. Performance Profile
- Lock-free fast-path reads (~56–60 ns); 64 striped locks for tag updates; atomic `Interlocked` ticks in `MemoryCacheEntry`.

### 10. Common Errors
- Instantiating `new MemoryCacheProvider()` per HTTP request instead of singleton DI registration.

### 11. When to Use
Use as the primary L1 cache in single-node or hybrid multi-tier architectures.

### 12. When NOT to Use
Do not use alone when state must be shared across multiple scaled-out replicas; pair with `RedisCacheProvider` via `HybridCacheProvider`.

---

## `EricksonLopez.Caching.HybridCacheProvider` & `MicrosoftHybridCacheProvider`

### 1. Signature
```csharp
public sealed class HybridCacheProvider : ITaggedCacheProvider
{
    public static readonly TimeSpan DefaultLocalPromotionDuration; // 30 seconds
    public HybridCacheProvider(ICacheProvider localCache, ICacheProvider distributedCache);
    public HybridCacheProvider(ICacheProvider localCache, ICacheProvider distributedCache, bool failOpenOnRemoval);
    public HybridCacheProvider(ICacheProvider localCache, ICacheProvider distributedCache, bool failOpenOnRemoval, TimeSpan? defaultLocalPromotionDuration);
}

public sealed class MicrosoftHybridCacheProvider : ITaggedCacheProvider
{
    public MicrosoftHybridCacheProvider(HybridCache hybridCache, TimeProvider? timeProvider = null);
    public MicrosoftHybridCacheProvider(HybridCache hybridCache, IMemoryCache? localCache, IDistributedCache? distributedCache, TimeProvider? timeProvider = null);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `localCache` | `ICacheProvider` / `IMemoryCache?` | L1 fast local cache. | Cannot be `null` on `HybridCacheProvider` | None (required) |
| `distributedCache` | `ICacheProvider` / `IDistributedCache?` | L2 shared distributed cache. | Cannot be `null` on `HybridCacheProvider` | None (required) |
| `failOpenOnRemoval` | `bool` | Defaults to `false` (fail-closed distributed invalidation). | Must satisfy contract type and state invariants | `false` (fail-closed distributed invalidation` |
| `defaultLocalPromotionDuration` | `TimeSpan?` | Bounded L1 TTL applied when promoting L2 hits (defaults to 30s). | Optional; may be `null` | `30s` |
| `hybridCache` | `HybridCache` | Underlying Microsoft `HybridCache`. | Cannot be `null` | None (required) |

### 3. Returns
All methods implement `ITaggedCacheProvider` returning `Task<Result<...>>`.

### 4. Exceptions & Failure Contracts
- `ArgumentNullException` on null required dependencies; `OperationCanceledException` always propagated.
- `Cache.Hybrid.L2RemovalFailed`, `Cache.Hybrid.L2PrefixRemovalFailed`, `Cache.Hybrid.L2TagRemovalFailed` when `failOpenOnRemoval == false` and L2 fails.

### 5. Remarks
`HybridCacheProvider` marks `l2Faulted = true` after the first L2 probe failure within a `GetOrCreateAsync` call to prevent cascading retries during outages.

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Caching;

namespace ApiRef.HybridProvidersBasic;

public static class Example
{
    public static HybridCacheProvider CreateStrict(ICacheProvider l1, ICacheProvider l2) =>
        new(l1, l2, failOpenOnRemoval: false, defaultLocalPromotionDuration: TimeSpan.FromSeconds(15));
}
```

### 7. Advanced Example
```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Caching;
using Microsoft.Extensions.DependencyInjection;

namespace ApiRef.HybridProvidersAdvanced;

[JsonSerializable(typeof(string))]
internal sealed partial class DemoJsonContext : JsonSerializerContext { }

public static class Example
{
    public static MicrosoftHybridCacheProvider CreateViaDi()
    {
        var services = new ServiceCollection();
        services.AddMicrosoftHybridCache(jsonSerializerContext: DemoJsonContext.Default);
        var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<MicrosoftHybridCacheProvider>();
    }
}
```

### 8. Best Practices
- Keep `failOpenOnRemoval: false` (default) for security-sensitive or consistency-critical invalidations.

### 9. Performance Profile
- `HybridCacheProvider` L1 hit: delegates directly to L1 (`~60 ns`).
- `MicrosoftHybridCacheProvider` hit: `~301 ns`, `~232 B` allocated.

### 10. Common Errors
- Passing the exact same `MemoryCacheProvider` instance as both `localCache` and `distributedCache` in production.

### 11. When to Use
Use `HybridCacheProvider` for `EricksonLopez` L1+L2 composition, or `MicrosoftHybridCacheProvider` when standardizing on `Microsoft.Extensions.Caching.Hybrid`.

### 12. When NOT to Use
Do not use in single-instance CLI tools or unit workers where `MemoryCacheProvider` alone is sufficient.

---

## `EricksonLopez.Caching.TenantPartitionedCacheProvider`

### 1. Signature
```csharp
public sealed class TenantPartitionedCacheProvider : ITaggedCacheProvider
{
    public TenantPartitionedCacheProvider(ICacheProvider innerProvider, Func<string?> tenantIdResolver);
    public Task<Result<bool>> ClearCurrentTenantAsync(CancellationToken cancellationToken = default);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `innerProvider` | `ICacheProvider` | Decorated provider (`MemoryCacheProvider`, `HybridCacheProvider`, `RedisCacheProvider`, or `MicrosoftHybridCacheProvider`). | Cannot be `null` | None (required) |
| `tenantIdResolver` | `Func<string?>` | Resolves current tenant identifier per call. | Must return non-null, non-whitespace string (`InvalidOperationException` otherwise) | None (required) |
| `cancellationToken` | `CancellationToken` | Cancellation token for `ClearCurrentTenantAsync`. | Cooperative cancellation token; checked before I/O or async waits | `default` (`CancellationToken.None`) |

### 3. Returns
`ClearCurrentTenantAsync` returns `Task<Result<bool>>` after calling `RemoveByPrefixAsync($"tenant:{escapedTenantId}:")`.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentNullException`, `InvalidOperationException` (when resolved tenant ID is null, empty, or whitespace — fail-closed `BC-015`).
- **Functional Failures**: `Cache.TagsNotSupported` if `innerProvider` does not implement `ITaggedCacheProvider`.

### 5. Remarks
Escapes tenant identifiers using `Uri.EscapeDataString` to prevent colon-injection cross-tenant key spoofing (`BC-013`). `GetManyAsync` transparently un-prefixes keys back to original logical keys in the returned dictionary.

### 6. Basic Example
```csharp
using System.Threading.Tasks;
using EricksonLopez.Caching;

namespace ApiRef.TenantBasic;

public static class Example
{
    public static async Task<string?> ReadForTenantAsync(ICacheProvider inner, string tenantId)
    {
        var tenantCache = new TenantPartitionedCacheProvider(inner, () => tenantId);
        await tenantCache.SetAsync("theme", "dark");
        return (await tenantCache.GetAsync<string>("theme")).Value;
    }
}
```

### 7. Advanced Example
```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace ApiRef.TenantAdvanced;

public static class Example
{
    public static Task<Result<bool>> OffboardTenantAsync(TenantPartitionedCacheProvider tenantCache, CancellationToken ct) =>
        tenantCache.ClearCurrentTenantAsync(ct);
}
```

### 8. Best Practices
- Register via `services.AddTenantPartitionedCache(...)`; `AddHybridCache`, `AddMicrosoftHybridCache`, and `AddRedisCaching` automatically re-apply the tenant decorator.

### 9. Performance Profile
- Adds `~2-3 ns` / `~80 B` string formatting overhead over the inner provider (`~62.97 ns` total on `MemoryCacheProvider`).

### 10. Common Errors
- Returning `null` from `tenantIdResolver` in background jobs; inject an explicit `"system"` tenant or the unwrapped inner provider.

### 11. When to Use
Mandatory for all multi-tenant SaaS endpoints sharing a cache instance or Redis cluster.

### 12. When NOT to Use
Do not wrap truly global, tenant-agnostic static reference tables inside a tenant partition.

---

## `EricksonLopez.Caching.CacheDiagnostics`

### 1. Signature
```csharp
public static class CacheDiagnostics
{
    public const string MeterName = "EricksonLopez.Caching";
    public const string ActivitySourceName = "EricksonLopez.Caching";
    public static readonly ActivitySource ActivitySource;
    public static bool IncludeSensitiveKeyTags { get; set; }

    public static Activity? StartActivity(string operation, string provider, string key, bool? includeSensitiveKey = null);
    public static void RecordHit(string provider, string operation = "get");
    public static void RecordMiss(string provider, string operation = "get");
    public static void RecordStampedePrevented(string provider);
    public static void RecordEviction(string provider, string reason, long count = 1);
    public static void RecordError(string provider, string errorCode);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `operation` | `string` | Operation name (e.g., `"get"`, `"set"`, `"get_or_create"`). | Non-null reference required (`ArgumentNullException` if `null`) | `"get"` |
| `provider` | `string` | Provider tag (`"memory"`, `"redis"`, `"hybrid"`, `"microsoft-hybrid"`). | Non-null reference required (`ArgumentNullException` if `null`) | None (required) |
| `key` | `string` | Cache key; redacted to `"[redacted]"` unless `IncludeSensitiveKeyTags` or `includeSensitiveKey` is `true`. | Non-null reference required (`ArgumentNullException` if `null`) | None (required) |
| `includeSensitiveKey` | `bool?` | Optional per-call override for raw `cache.key` emission. | Optional; may be `null` | `null` |
| `reason` | `string` | Eviction reason (`"explicit"`, `"expired"`, `"prefix"`, `"tag"`, `"capacity_compaction"`). | Non-null reference required (`ArgumentNullException` if `null`) | None (required) |
| `count` | `long` | Eviction count (no-op when `<= 0`). | Eviction count (no-op when `<= 0`) | `1` |
| `errorCode` | `string` | Diagnostic error code tag. | Non-null reference required (`ArgumentNullException` if `null`) | None (required) |

### 3. Returns
`StartActivity` returns `Activity?` (`null` when `!ActivitySource.HasListeners()`); all `Record*` methods return `void`.

### 4. Exceptions & Failure Contracts
Never throws; uses zero-allocation `TagList` structs and atomic `Volatile.Read`/`Volatile.Write` for `IncludeSensitiveKeyTags`.

### 5. Remarks
Instrument version is `"2.0.0"`. Emits `cache.hits`, `cache.misses`, `cache.stampedes_prevented`, `cache.evictions`, and `cache.errors` counters.

### 6. Basic Example
```csharp
using EricksonLopez.Caching;

namespace ApiRef.DiagnosticsBasic;

public static class Example
{
    public static void Emit()
    {
        CacheDiagnostics.RecordHit("memory", "get");
        CacheDiagnostics.RecordMiss("memory", "get");
    }
}
```

### 7. Advanced Example
```csharp
using System.Diagnostics;
using EricksonLopez.Caching;

namespace ApiRef.DiagnosticsAdvanced;

public static class Example
{
    public static void TraceWithRedactionControl()
    {
        using Activity? safeSpan = CacheDiagnostics.StartActivity("get", "memory", "pii:email@example.com");
        using Activity? debugSpan = CacheDiagnostics.StartActivity("get", "memory", "catalog:sku:1", includeSensitiveKey: true);
    }
}
```

### 8. Best Practices
- Leave `IncludeSensitiveKeyTags = false` in production to prevent PII leakage in telemetry backends.

### 9. Performance Profile
- `StartActivity`: `0 B` when no `ActivityListener` is attached.
- `Record*`: allocation-free stack `TagList`.

### 10. Common Errors
- Enabling `IncludeSensitiveKeyTags = true` globally when tenant keys contain emails or tokens.

### 11. When to Use
Use `MeterName` and `ActivitySourceName` when configuring OpenTelemetry, and call `Record*` in custom `ICacheProvider` implementations.

### 12. When NOT to Use
Do not register duplicate `Meter` instances with the same `"EricksonLopez.Caching"` name.

---

## `EricksonLopez.Caching.CachingServiceCollectionExtensions`

### 1. Signature
```csharp
public static class CachingServiceCollectionExtensions
{
    public static IServiceCollection AddMemoryCacheProvider(this IServiceCollection services);
    public static IServiceCollection AddMemoryCacheProvider(this IServiceCollection services, Action<MemoryCacheOptions>? configure);
    public static IServiceCollection AddCacheInvalidator(this IServiceCollection services);
    public static IServiceCollection AddCacheInvalidator<TInvalidator>(this IServiceCollection services) where TInvalidator : class, ICacheInvalidator;
    public static IServiceCollection AddHybridCache(this IServiceCollection services, Func<IServiceProvider, ICacheProvider> localCacheFactory, Func<IServiceProvider, ICacheProvider> distributedCacheFactory);
    public static IHybridCacheBuilder AddMicrosoftHybridCache(this IServiceCollection services, Action<Microsoft.Extensions.Caching.Hybrid.HybridCacheOptions>? configure = null, JsonSerializerContext? jsonSerializerContext = null);
    public static IServiceCollection AddTenantPartitionedCache(this IServiceCollection services, Func<IServiceProvider, string?> tenantIdResolver);
    public static void ReapplyTenantPartitionIfConfigured(IServiceCollection services);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `services` | `IServiceCollection` | Target DI container. | Cannot be `null` | None (required) |
| `configure` | `Action<MemoryCacheOptions>?` / `Action<HybridCacheOptions>?` | Optional configuration callback. | Optional; may be `null` | `null` |
| `localCacheFactory` / `distributedCacheFactory` | `Func<IServiceProvider, ICacheProvider>` | Factories resolving L1 and L2 providers. | Cannot be `null` | None (required) |
| `jsonSerializerContext` | `JsonSerializerContext?` | Optional source-generated context for `MicrosoftHybridCacheProvider` AOT serialization. | Optional; may be `null` | `null` |
| `tenantIdResolver` | `Func<IServiceProvider, string?>` | Dynamic tenant resolver delegate. | Cannot be `null` | None (required) |

### 3. Returns
`IServiceCollection` (or `IHybridCacheBuilder` for `AddMicrosoftHybridCache`; `void` for `ReapplyTenantPartitionIfConfigured`).

### 4. Exceptions & Failure Contracts
- `ArgumentNullException` on null `services`, factories, or `tenantIdResolver`.

### 5. Remarks
`AddMemoryCacheProvider` uses `TryAddSingleton` (`BC-009`) to preserve prior registrations. `AddHybridCache`, `AddMicrosoftHybridCache`, and `AddRedisCaching` automatically invoke `ReapplyTenantPartitionIfConfigured`.

### 6. Basic Example
```csharp
using EricksonLopez.Caching;
using Microsoft.Extensions.DependencyInjection;

namespace ApiRef.DiCoreBasic;

public static class Example
{
    public static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddMemoryCacheProvider();
        services.AddCacheInvalidator();
        return services.BuildServiceProvider();
    }
}
```

### 7. Advanced Example
```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Caching;
using Microsoft.Extensions.DependencyInjection;

namespace ApiRef.DiCoreAdvanced;

[JsonSerializable(typeof(string))]
internal sealed partial class AppJsonContext : JsonSerializerContext { }

public static class Example
{
    public static ServiceProvider BuildTenantHybrid()
    {
        var services = new ServiceCollection();
        services.AddTenantPartitionedCache(_ => "tenant-a");
        services.AddMicrosoftHybridCache(jsonSerializerContext: AppJsonContext.Default);
        services.AddCacheInvalidator();
        return services.BuildServiceProvider();
    }
}
```

### 8. Best Practices
- Call `AddMemoryCacheProvider()` before `AddTenantPartitionedCache()` or let `AddHybridCache` / `AddMicrosoftHybridCache` automatically re-apply tenant wrapping.

### 9. Performance Profile
- Startup-only DI descriptor registration (`Singleton` for providers, `Scoped` for `ICacheInvalidator`).

### 10. Common Errors
- Calling `ReapplyTenantPartitionIfConfigured(services)` twice consecutively without registering a new inner `ICacheProvider` in between.

### 11. When to Use
Use in `Program.cs` or modular `IServiceCollection` extension methods.

### 12. When NOT to Use
Do not register `ICacheProvider` as `Transient`; single-flight locks and in-memory entries require `Singleton` lifetime.

---

## `EricksonLopez.Caching.Redis.RedisCacheOptions` & `RedisCacheProvider`

### 1. Signature
```csharp
public sealed class RedisCacheOptions
{
    public string Configuration { get; set; }
    public string? InstanceName { get; set; }
    public TimeSpan DefaultAbsoluteExpiration { get; set; }
    public int Database { get; set; }
    public int MaxRetries { get; set; }
    public TimeSpan RetryDelay { get; set; }
    public TimeSpan LockTimeout { get; set; }
    public TimeSpan LockRetryInterval { get; set; }
    public TimeSpan MaxLockWaitTime { get; set; }
    public ICacheSerializer? Serializer { get; set; }
    public JsonSerializerContext? JsonSerializerContext { get; set; }
    public bool FailOpen { get; set; }
}

public sealed class RedisCacheProvider : ITaggedCacheProvider, IDisposable, IAsyncDisposable
{
    public RedisCacheProvider(IConnectionMultiplexer connection, IOptions<RedisCacheOptions> options, ILogger<RedisCacheProvider> logger, ICacheSerializer? serializer = null);
    public RedisCacheProvider(IConnectionMultiplexer connection, IOptions<RedisCacheOptions> options, ILogger<RedisCacheProvider> logger, ICacheSerializer? serializer, TimeProvider? timeProvider);
    public void Dispose();
    public ValueTask DisposeAsync();
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `connection` | `IConnectionMultiplexer` | Shared Redis multiplexer. | Cannot be `null` | None (required) |
| `options` | `IOptions<RedisCacheOptions>` | Configuration wrapper. | Cannot be `null` | None (required) |
| `logger` | `ILogger<RedisCacheProvider>` | Logger instance. | Cannot be `null` | None (required) |
| `serializer` | `ICacheSerializer?` | Optional custom serializer (defaults to `JsonSerializerContext` or `SystemTextJsonCacheSerializer.Default`). | Optional; may be `null` | `null` |
| `timeProvider` | `TimeProvider?` | Optional clock abstraction for sliding expiration and retry delays. | Optional; may be `null` | `null` |

### 3. Returns
`Dispose()` returns `void`; `DisposeAsync()` returns `ValueTask`; all cache methods return `Task<Result<...>>`.

### 4. Exceptions & Failure Contracts
- **Guard Exceptions**: `ArgumentException` on blank `Configuration` or reserved keys (`tag:*`, `*:__lock`, `*:__tags`, `*:__sliding`), `ArgumentOutOfRangeException` on invalid `RedisCacheOptions` bounds, `ObjectDisposedException` after disposal.
- **Functional Failures**: `Cache.Redis.ConnectionFailed`, `Cache.Redis.FactoryFailed`, `Cache.Redis.SerializationFailed`, `Cache.Redis.DeserializationFailed`.

### 5. Remarks
Uses `Guid.CreateVersion7()` lock tokens, exponential full-jitter retry backoff, bounded `:__sliding` metadata (max 4,096 local tracked entries), and atomic Lua scripts (`UnlockLuaScript`, `PrefixDeletionLuaScript`, `TagDeletionLuaScript`).

### 6. Basic Example
```csharp
using System;
using EricksonLopez.Caching.Redis;

namespace ApiRef.RedisProviderBasic;

public static class Example
{
    public static RedisCacheOptions Configure() =>
        new()
        {
            Configuration = "localhost:6379,abortConnect=false",
            InstanceName = "orders",
            FailOpen = true
        };
}
```

### 7. Advanced Example
```csharp
using System;
using System.Text.Json.Serialization;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace ApiRef.RedisProviderAdvanced;

[JsonSerializable(typeof(string))]
internal sealed partial class RedisAotContext : JsonSerializerContext { }

public static class Example
{
    public static RedisCacheProvider Create(IConnectionMultiplexer mux) =>
        new(
            mux,
            Options.Create(new RedisCacheOptions { InstanceName = "prod", MaxRetries = 3, LockTimeout = TimeSpan.FromSeconds(15) }),
            NullLogger<RedisCacheProvider>.Instance,
            new SystemTextJsonCacheSerializer(RedisAotContext.Default),
            TimeProvider.System);
}
```

### 8. Best Practices
- Share a single `IConnectionMultiplexer` across the process and configure `JsonSerializerContext` for Native AOT.

### 9. Performance Profile
- In-process `LockHolder` coalescing avoids duplicate Redis `SETNX` spin loops within the same instance; `MGET`/`DEL` batch operations minimize round-trips.

### 10. Common Errors
- Using user cache keys starting with `"tag:"` or ending with `":__lock"`, `":__tags"`, or `":__sliding"`, which throw `ArgumentException`.

### 11. When to Use
Use as the L2 distributed cache provider in multi-instance services.

### 12. When NOT to Use
Do not use `RedisCacheProvider` when using `MicrosoftHybridCacheProvider` as your `ICacheProvider`; register `RedisDistributedCache` via `AddRedisDistributedCache` instead.

---

## `EricksonLopez.Caching.Redis.RedisDistributedCache` & `CachingRedisServiceCollectionExtensions`

### 1. Signature
```csharp
public sealed class RedisDistributedCache : IBufferDistributedCache
{
    public RedisDistributedCache(IConnectionMultiplexer connection, IOptions<RedisCacheOptions> options, TimeProvider? timeProvider = null);
    public byte[]? Get(string key);
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default);
    public bool TryGet(string key, IBufferWriter<byte> destination);
    public ValueTask<bool> TryGetAsync(string key, IBufferWriter<byte> destination, CancellationToken token = default);
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options);
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default);
    public void Set(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options);
    public ValueTask SetAsync(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options, CancellationToken token = default);
    public void Refresh(string key);
    public Task RefreshAsync(string key, CancellationToken token = default);
    public void Remove(string key);
    public Task RemoveAsync(string key, CancellationToken token = default);
}

public static class CachingRedisServiceCollectionExtensions
{
    public static IServiceCollection AddRedisCaching(this IServiceCollection services, Action<RedisCacheOptions> configure);
    public static IServiceCollection AddRedisCaching(this IServiceCollection services, IConnectionMultiplexer connectionMultiplexer, Action<RedisCacheOptions>? configure = null);
    public static IServiceCollection AddRedisCaching(this IServiceCollection services, Func<IServiceProvider, IConnectionMultiplexer> connectionMultiplexerFactory, Action<RedisCacheOptions>? configure = null);
    public static IServiceCollection AddRedisDistributedCache(this IServiceCollection services, Action<RedisCacheOptions> configure);
    public static IServiceCollection AddRedisDistributedCache(this IServiceCollection services, IConnectionMultiplexer connectionMultiplexer, Action<RedisCacheOptions>? configure = null);
    public static IServiceCollection AddRedisDistributedCache(this IServiceCollection services, Func<IServiceProvider, IConnectionMultiplexer> connectionMultiplexerFactory, Action<RedisCacheOptions>? configure = null);
}
```

### 2. Parameters
| Parameter | Type | Description | Invariants / Constraints | Default |
|---|---|---|---|---|
| `connection` / `connectionMultiplexer` | `IConnectionMultiplexer` | Redis multiplexer. | Cannot be `null` | None (required) |
| `options` | `IOptions<RedisCacheOptions>` | Configuration options (`InstanceName`, `Database`, `DefaultAbsoluteExpiration`). | Non-null reference required (`ArgumentNullException` if `null`) | None (required) |
| `key` | `string` | Cache key. | Cannot be `null` | None (required) |
| `destination` | `IBufferWriter<byte>` | Target buffer writer for zero-copy `TryGet` / `TryGetAsync`. | Cannot be `null` | None (required) |
| `value` | `byte[]` / `ReadOnlySequence<byte>` | Payload bytes (`byte[]` cannot be `null`). | Payload bytes (`byte[]` cannot be `null`) | None (required) |
| `distributedCacheOptions` | `DistributedCacheEntryOptions` | Standard Microsoft expiration options. | Cannot be `null` | None (required) |

### 3. Returns
Returns `byte[]?`, `bool`, `ValueTask<bool>`, `Task`, `ValueTask`, or `IServiceCollection` according to `IBufferDistributedCache` / DI contracts.

### 4. Exceptions & Failure Contracts
- `ArgumentNullException` on null arguments; `OperationCanceledException` when `token` is already cancelled; `RedisException` on unrecoverable Redis failure.

### 5. Remarks
Stores entries in Redis Hashes (`absexp`, `sldexp`, `data`) so sliding expiration and absolute ceilings remain atomic and Native AOT compatible without Lua dependency. `AddRedisDistributedCache` intentionally preserves any existing `ICacheProvider` registration.

### 6. Basic Example
```csharp
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

namespace ApiRef.RedisDistBasic;

public static class Example
{
    public static ServiceProvider RegisterDistributedOnly()
    {
        var services = new ServiceCollection();
        services.AddRedisDistributedCache(options =>
        {
            options.Configuration = "localhost:6379,abortConnect=false";
            options.InstanceName = "hybrid-l2";
        });
        return services.BuildServiceProvider();
    }
}
```

### 7. Advanced Example
```csharp
using System;
using System.Buffers;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace ApiRef.RedisDistAdvanced;

[JsonSerializable(typeof(string))]
internal sealed partial class HybridL2JsonContext : JsonSerializerContext { }

public static class Example
{
    public static void ConfigureWithMicrosoftHybrid(IServiceCollection services, IConnectionMultiplexer mux)
    {
        services.AddRedisDistributedCache(mux, opts => opts.InstanceName = "catalog-l2");
        services.AddMicrosoftHybridCache(jsonSerializerContext: HybridL2JsonContext.Default);
    }

    public static ValueTask WriteSequenceAsync(IBufferDistributedCache cache, string key, byte[] data, CancellationToken ct) =>
        cache.SetAsync(key, new ReadOnlySequence<byte>(data), new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(10) }, ct);
}
```

### 8. Best Practices
- Pair `AddRedisDistributedCache` with `AddMicrosoftHybridCache` when adopting `Microsoft.Extensions.Caching.Hybrid` (`ADR-050`).

### 9. Performance Profile
- `TryGetAsync` / `SetAsync(ReadOnlySequence<byte>)` integrate with pooled buffers in `HybridCache` to minimize LOH allocations.

### 10. Common Errors
- Calling `AddRedisCaching` instead of `AddRedisDistributedCache` when `MicrosoftHybridCacheProvider` is intended to remain the active `ICacheProvider`.

### 11. When to Use
Use when you need a Native AOT-safe `IBufferDistributedCache` / `IDistributedCache` L2 backing store for `MicrosoftHybridCacheProvider` or ASP.NET Core session/output caching.

### 12. When NOT to Use
Do not use `RedisDistributedCache` directly if you want `Result<T>` error wrapping, stampede `SETNX` locks, and tag/prefix invalidation; use `RedisCacheProvider` instead.
