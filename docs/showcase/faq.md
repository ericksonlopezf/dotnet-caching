# FAQ — `EricksonLopez.Caching`

---

### Does a cache miss return `Result.Failure`?
**No.** A cache miss always returns `Result<T?>.Success(default)`. `Result.Failure` is only returned for operational errors (e.g., an unhandled factory exception with no valid fail-safe stale entry, Redis connection exhaustion with `FailOpen = false`, or JSON deserialization failures).

### When should I use `GetAsync<T>` vs. `GetOrCreateAsync<T>`?
- `GetAsync<T>`: Inspects cache state without triggering an origin computation.
- `GetOrCreateAsync<T>`: Preferred cache-aside primitive with single-flight stampede protection.

### What happens if `GetOrCreateAsync` is invoked with 1,000 concurrent requests?
Only **1 request** executes the factory delegate. Concurrent callers wait asynchronously on the per-key `SemaphoreSlim` (`MemoryCacheProvider`) or local coalescing + Redis `SETNX` lease (`RedisCacheProvider`).

### What happens when `MaxCapacity` is reached in `MemoryCacheProvider`?
`MemoryCacheProvider` runs `CompactIfNeeded()`, sweeping expired entries first and evicting `CompactPercentage` (defaults to `0.25`, i.e., 25%) of least-recently-accessed entries while emitting `CacheDiagnostics.RecordEviction("memory", "capacity_compaction", count)`.

### Why does `TenantPartitionedCacheProvider` throw `InvalidOperationException` on null/empty tenants?
Under `BC-015`, `TenantPartitionedCacheProvider` fails closed rather than falling back to a shared `"default:"` namespace, preventing cross-tenant data crossover on unauthenticated or misconfigured background paths.

### What is `MicrosoftHybridCacheProvider` vs. `HybridCacheProvider`?
- `HybridCacheProvider`: Coordinates `EricksonLopez.Caching`'s `ICacheProvider` L1 + L2 tiers with `FailSafeMaxStale`, `DefaultLocalPromotionDuration` (30s), and `failOpenOnRemoval` control.
- `MicrosoftHybridCacheProvider` (`ADR-050`): Wraps .NET 10 `Microsoft.Extensions.Caching.Hybrid.HybridCache` backed by `RedisDistributedCache` (`IBufferDistributedCache`) and `JsonTypeInfoHybridCacheSerializer<T>` for Native AOT.

### Does the Showcase require a live Redis instance?
**No.** Running `--all` executes `Levels 00–11` deterministically in memory using `MemoryCacheProvider`, `MicrosoftHybridCacheProvider`, and `FakeConnectionMultiplexer` option/guard verification with exit code `0`.
