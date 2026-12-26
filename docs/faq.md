# Frequently Asked Questions (FAQ) — `EricksonLopez.Caching`

Architectural concepts, stampede protection mechanics, Native AOT serialization, and multi-tenant isolation in `EricksonLopez.Caching`.

---

## 1. Stampede Protection & Hybrid Mechanics

### Does a cache miss return `Result.Failure`?
**No.** A cache miss always returns `Result<T?>.Success(default)`. `Result.Failure` is returned only for operational errors (e.g., an unhandled origin factory exception with no valid fail-safe entry, Redis connection exhaustion when `FailOpen = false`, or payload deserialization errors).

### How does single-flight stampede protection work?
When multiple concurrent callers miss on the same cold key simultaneously:
1. **L1 In-Process Single-Flight (`MemoryCacheProvider`)**: A reference-counted per-key `SemaphoreSlim` (`LockHolder`) coalesces in-process requests so the origin factory executes once while followers await completion.
2. **L2 Distributed Lease (`RedisCacheProvider`)**: Local threads coalesce first on `_localLocks`, then the local leader acquires an atomic Redis `SETNX` lock (`{key}:__lock`) with a `Guid.CreateVersion7()` ownership token and Lua unlock script (`UnlockLuaScript`), while remote instances poll with jittered `LockRetryInterval`.

### What is the fail-safe stale cache serving behavior?
When `CacheEntryOptions.FailSafeMaxStale` is configured and an entry's primary TTL expires, `GetOrCreateAsync` keeps the expired value eligible during the grace window. If the origin factory throws a non-cancellation exception, `MemoryCacheProvider` returns `Result<T>.Success(staleValue)` and records a `"fail-safe"` hit in `CacheDiagnostics`.

### Why is Redis Pub/Sub L1 backplane excluded from Core?
Per [ADR-006](adr/adr-006-backplane-excluded-from-core.md), cross-node L1 staleness is bounded deterministically via `HybridCacheEntryOptions.LocalCacheDuration` and `HybridCacheProvider.DefaultLocalPromotionDuration` (30s) without coupling core caching to Pub/Sub fanout complexity.

---

## 2. Multi-Tenancy, Security & Native AOT

### How are multi-tenant cache keys and tags partitioned?
`TenantPartitionedCacheProvider` (in `EricksonLopez.Caching`) resolves the current tenant identifier on every call, encodes it with `Uri.EscapeDataString`, and prefixes all keys (`tenant:{escapedTenantId}:{key}`) and tags (`tenant:{escapedTenantId}:tag:{tag}`). It fails closed by throwing `InvalidOperationException` if the resolved tenant identifier is `null`, empty, or whitespace.

### Are cached payloads trim-compatible under Native AOT?
Yes. Both `EricksonLopez.Caching` and `EricksonLopez.Caching.Redis` compile with `<IsAotCompatible>true</IsAotCompatible>` and `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`. For reflection-free Native AOT serialization, supply a source-generated `JsonSerializerContext` via `SystemTextJsonCacheSerializer(context)`, `RedisCacheOptions.JsonSerializerContext`, or `AddMicrosoftHybridCache(..., jsonSerializerContext: ...)`.

### Does `CacheDiagnostics` emit raw cache keys in OpenTelemetry spans?
**No, by default.** `CacheDiagnostics.IncludeSensitiveKeyTags` defaults to `false`, redacting the `cache.key` span tag to `"[redacted]"` to prevent PII leakage unless explicitly enabled.

### Does the Showcase require a live Redis server?
**No.** Running `dotnet run --project samples/EricksonLopez.Caching.Showcase/EricksonLopez.Caching.Showcase.csproj -- --all` completes locally in under 1 second with exit code `0` using in-memory `MemoryCacheProvider`, `MicrosoftHybridCacheProvider`, and `FakeConnectionMultiplexer` boundary checks.
