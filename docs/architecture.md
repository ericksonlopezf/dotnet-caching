# Architecture Guide — EricksonLopez.Caching

> **Architectural Layer**: Layer 4 (Adapters & Infrastructure / Caching)  
> **Target Frameworks**: .NET 10.0 LTS (`net10.0`)  
> **Core Invariants**: Single-Flight Stampede Protection, Fail-Closed Multi-Tenant Keyspace Scoping, Tiered L1/L2 TTLs with Bounded Promotion, Functional `Result<T>` Control Flow, Reflection-Free Core with `Partial` Native AOT (`EX-AOT-PARTIAL`).

---

## 1. System Overview & Core Purpose

`EricksonLopez.Caching` provides an infrastructure caching engine governed by explicit domain invariants. It offers an in-process L1 engine (`MemoryCacheProvider`), a distributed L2 engine over `StackExchange.Redis` (`RedisCacheProvider`), a multi-tier coordinator (`HybridCacheProvider`), a fail-closed multi-tenant decorator (`TenantPartitionedCacheProvider`), and a command-side invalidation port (`ICacheInvalidator`).

Per [ADR-006](./adr/adr-006-backplane-excluded-from-core.md), Redis Pub/Sub L1 backplanes are intentionally excluded from Core; cross-replica L1 staleness is bounded deterministically via `HybridCacheEntryOptions.LocalCacheDuration` and `HybridCacheProvider.DefaultLocalPromotionDuration` (30 seconds).

---

## 2. Clean Architecture Layering & Port Contracts

- **Core Contracts (`EricksonLopez.Caching`)**: `ICacheProvider`, `ITaggedCacheProvider`, `ICacheInvalidator`, `ICacheSerializer`.
- **L1 In-Memory Engine (`MemoryCacheProvider`)**: Thread-safe concurrent storage with striped per-key tag synchronization, single-flight `SemaphoreSlim` stampede locks with leader cancellation decoupling, `FailSafeMaxStale` resilience, and bounded `MaxCapacity` compaction.
- **Multi-Tier Coordinators (`HybridCacheProvider`, `MicrosoftHybridCacheProvider`)**: Coordinate L1 and L2 with independent TTLs (`HybridCacheEntryOptions`), bounded L2-to-L1 promotion, fail-closed distributed removal by default (`failOpenOnRemoval: false`), single-probe L2 outage short-circuiting, and .NET 10 `Microsoft.Extensions.Caching.Hybrid.HybridCache` adaptation (`ADR-050`) with Native AOT `JsonTypeInfoHybridCacheSerializer<T>`.
- **Multi-Tenant Decorator (`TenantPartitionedCacheProvider`)**: Prefixes all keys (`tenant:{escapedTenantId}:{key}`) and tags (`tenant:{escapedTenantId}:tag:{tag}`), failing closed (`InvalidOperationException`) whenever the resolved tenant identifier is `null`, empty, or whitespace, and exposing `ClearCurrentTenantAsync`.
- **L2 Distributed Adapters (`EricksonLopez.Caching.Redis`)**: `RedisCacheProvider` implementing distributed `SETNX` single-flight leases with Lua token verification, monotonic tag-set TTL renewal on sliding entries, UTF-8 byte serialization, and Cluster-safe multi-endpoint prefix/tag eviction; plus `RedisDistributedCache` implementing `IBufferDistributedCache` / `IDistributedCache` for `MicrosoftHybridCacheProvider`.
- **Result Pattern Invariants**: Cache operations return `Result<T?>`, `Result<T>`, `Result<bool>`, or `Result<long>` via `EricksonLopez.Result`.

---

## 3. Runtime Lifecycles (Bootstrap, Execution, Teardown)

- **Bootstrap**: Registered via `services.AddMemoryCacheProvider()`, `services.AddRedisCaching(...)`, `services.AddRedisDistributedCache(...)`, `services.AddHybridCache(...)`, `services.AddMicrosoftHybridCache(...)`, `services.AddTenantPartitionedCache(...)`, and `services.AddCacheInvalidator()`.
- **Execution Pipeline (`HybridCacheProvider.GetOrCreateAsync`)**:
  1. Check L1 `MemoryCacheProvider` (`GetAsync` + `ExistsAsync` for default/null values). Return immediately on hit.
  2. Probe L2 `RedisCacheProvider` once. On hit, promote to L1 with bounded `_promotionOptions` TTL and return. If L2 reports an infrastructure fault, mark `l2Faulted = true` to short-circuit cascading retries.
  3. Acquire local per-key single-flight `SemaphoreSlim` inside `MemoryCacheProvider.GetOrCreateAsync`.
  4. Re-check L2 (if healthy) and coordinate distributed single-flight via `RedisCacheProvider.GetOrCreateAsync` (`SETNX` lease + jittered polling).
  5. Execute the origin `factory` delegate once, persist to L2 (if healthy) and L1, and release locks.
- **Teardown**: `MemoryCacheProvider.Dispose()` and `RedisCacheProvider.DisposeAsync()` deterministically stop background timers, clear local state, and reject post-disposal operations with `ObjectDisposedException`.

---

## 4. Invariant Enforcement & Result Pattern

- **Invariant 1 — Stampede-Proof Single-Flight**: Concurrent misses coalesce locally on keyed `SemaphoreSlim` gates and across nodes via Redis `SETNX` token leases. Impatient callers cancelling their own `CancellationToken` do not abort an in-flight leader while other local followers remain active.
- **Invariant 2 — Fail-Closed Multi-Tenancy**: `TenantPartitionedCacheProvider` URI-escapes tenant IDs and throws `InvalidOperationException` on missing/whitespace tenant context, preventing fallback into any shared namespace.
- **Invariant 3 — Bounded Hybrid Coherence & Fail-Closed Invalidations**: L2-to-L1 promotions carry a bounded TTL (`DefaultLocalPromotionDuration = 30s`), and `HybridCacheProvider` defaults to `failOpenOnRemoval: false` so distributed invalidation failures are surfaced rather than silently reported as `Success(true)`.
- **Invariant 4 — Strict Cancellation Propagation**: Pre-cancelled or mid-flight cancelled `CancellationToken` instances always propagate `OperationCanceledException`, even when `RedisCacheOptions.FailOpen` is enabled.

### 4.1 Distributed Caching Guarantees (`(a)–(e)` Physical Contract)

1. **(a) Preconditions**: `key` and `factory` must be non-`null`; `prefix` and `tag` must be non-whitespace (`ArgumentException.ThrowIfNullOrWhiteSpace`); durations must satisfy `TimeSpan.Zero < duration <= CacheEntryOptions.MaxAllowedDuration` (3,650 days); `RedisCacheProvider` rejects keys starting with `tag:` or ending with `:__lock`, `:__tags`, or `:__sliding`; `TenantPartitionedCacheProvider` requires a non-whitespace tenant ID (`InvalidOperationException` fail-closed).
2. **(b) Consistency & Staleness Boundary**: `EricksonLopez.Caching` guarantees **eventual consistency** across nodes, **not** linearizability across L1+L2 or cluster replicas. Because Redis Pub/Sub L1 backplanes are permanently excluded ([ADR-006](./adr/adr-006-backplane-excluded-from-core.md)), remote pod L1 caches remain stale until `LocalCacheDuration` / `DefaultLocalPromotionDuration` (30s) expires; L1+L2 writes are sequential without two-phase commit; and Redis Master→Replica failover is asynchronous.
3. **(c) Failure Model (`Result<T>` vs. Guard Exceptions)**: Caller precondition errors and `OperationCanceledException` fail fast via exceptions. Operational failures (origin factory faults without valid fail-safe stale entries, Redis connectivity timeouts when `FailOpen = false`, serialization/deserialization faults, L2 removal failures under `failOpenOnRemoval = false`) return explicit `Result<T>.Failure(Error)`. Cache misses return `Result<T?>.Success(default)` (never `Failure`).
4. **(d) Temporal, TTL & Lease Semantics**: Entries enforce absolute, sliding, and `FailSafeMaxStale` windows (`Interlocked` tick storage in L1; `:__sliding` `sliding_ms:{ms};abs_ticks:{utcTicks}` ceiling and monotonic `tag:{tag}` TTL extension in L2). Distributed `SETNX` locks (`{key}:__lock`, `Guid.CreateVersion7()` token, `LockTimeout = 30s` default) have **no fencing tokens and no lease watchdog**—they act strictly as best-effort single-flight coalescing for idempotent read projections, never as transactional mutual exclusion.
5. **(e) Safety & Liveness Guarantees**: In-process L1 single-flight decouples an impatient leader's `CancellationToken` via `CompleteDeferredFlightAsync` while local waiters remain active. During L2 outages, `HybridCacheProvider` short-circuits repeated L2 probes within a single `GetOrCreateAsync` invocation (`l2Faulted = true`), and `RedisCacheProvider` falls back to origin factory execution if `MaxLockWaitTime` (30s default) expires so callers maintain liveness.

---

## 5. Native AOT & Serialization Principles (`Partial` — `EX-AOT-PARTIAL`)

- Both `EricksonLopez.Caching` and `EricksonLopez.Caching.Redis` compile with `<IsAotCompatible>true</IsAotCompatible>` and `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`.
- Core providers (`MemoryCacheProvider`, `HybridCacheProvider`, `TenantPartitionedCacheProvider`, `RedisCacheProvider`, `RedisDistributedCache`) and diagnostic primitives are 100% reflection-free when paired with a source-generated `JsonSerializerContext` via `SystemTextJsonCacheSerializer(JsonSerializerContext)`, `RedisCacheOptions.JsonSerializerContext`, `SystemTextJsonHybridCacheSerializerFactory`, or `JsonTypeInfoHybridCacheSerializer<T>`.
- **`EX-AOT-PARTIAL` Exemptions**:
  1. `CachingServiceCollectionExtensions.AddMicrosoftHybridCache()` delegates to upstream `Microsoft.Extensions.Caching.Hybrid.AddHybridCache()`, whose default fallback serializer (`DefaultJsonSerializerFactory`) carries `[RequiresUnreferencedCode]` / `[RequiresDynamicCode]` (`IL2026`/`IL3050`/`IL2070`) when no `JsonSerializerContext` is provided.
  2. `SystemTextJsonCacheSerializer.Default` (used when `RedisCacheOptions.Serializer` and `RedisCacheOptions.JsonSerializerContext` are both omitted) uses reflection-based `System.Text.Json` and is unsupported under `PublishAot=true`.

---

## 6. Thread Safety & Concurrency Guarantees

- `MemoryCacheEntry` stores both `_lastAccessedAtTicks` and `_absoluteExpirationTicks` as `long` fields accessed atomically via `Interlocked`, preventing 24-byte `DateTimeOffset?` struct tearing.
- Bidirectional tag indices (`_entries`, `_keyTags`, `_tagKeys`) in `MemoryCacheProvider` are synchronized under 64 striped key locks ordered strictly before per-tag bucket locks (`KeyStripe -> tagSet`), guaranteeing deadlock-free linearizability.
- `CacheDiagnostics` defaults `IncludeSensitiveKeyTags` to `false`, redacting `cache.key` span attributes to `"[redacted]"` unless explicitly opted in.

---

## 7. Standardized 8-Diagram Mermaid Architecture Suite

### 7.1 Diagram 1: Overall System Architecture
```mermaid
graph TD
    subgraph HostApp ["Application Consumer"]
        QuerySvc["Query / Read Service"]
        CmdSvc["Command / Write Handler"]
    end

    subgraph CachingCore ["Core Package: EricksonLopez.Caching"]
        TenantDec["TenantPartitionedCacheProvider"]
        Invalidator["CacheInvalidator (ICacheInvalidator)"]
        Hybrid["HybridCacheProvider (L1 + L2)"]
        MsHybrid["MicrosoftHybridCacheProvider (ADR-050)"]
        L1Mem["MemoryCacheProvider (L1)"]
        Diag["CacheDiagnostics (Meter + ActivitySource v2.0.0)"]
    end

    subgraph DistributedPkg ["Distributed Package: EricksonLopez.Caching.Redis"]
        L2Redis["RedisCacheProvider (L2)"]
        L2Dist["RedisDistributedCache (IBufferDistributedCache)"]
        Serializer["SystemTextJsonCacheSerializer (UTF-8 / JsonSerializerContext)"]
    end

    subgraph Backends ["External Infrastructure"]
        RedisCluster[("Redis Standalone / Cluster")]
        OriginDb[("Origin Database (PostgreSQL / SQL)")]
    end

    QuerySvc --> TenantDec
    CmdSvc --> Invalidator
    Invalidator --> TenantDec
    TenantDec --> Hybrid
    TenantDec --> MsHybrid
    Hybrid --> L1Mem
    Hybrid --> L2Redis
    MsHybrid --> L2Dist
    L2Redis --> Serializer
    L2Redis --> RedisCluster
    L2Dist --> RedisCluster
    Hybrid --> OriginDb
    MsHybrid --> OriginDb
    L1Mem --> Diag
    Hybrid --> Diag
    MsHybrid --> Diag
    L2Redis --> Diag
```

---

### 7.2 Diagram 2: Hybrid `GetOrCreateAsync` Single-Flight & Outage Short-Circuit Flow
```mermaid
flowchart TD
    Req["GetOrCreateAsync(key, factory)"] --> CheckL1{"L1 Hit (or cached null)?"}
    CheckL1 -- Yes --> RetL1["Return L1 Value"]
    CheckL1 -- No --> ProbeL2{"Initial L2 Probe"}
    ProbeL2 -- Hit --> PromoteL1["Promote to L1 with Bounded TTL (30s)"] --> RetL2["Return L2 Value"]
    ProbeL2 -- L2 Fault --> MarkFault["Set l2Faulted = true (Short-Circuit L2)"] --> LockL1
    ProbeL2 -- Clean Miss --> LockL1["Acquire L1 Keyed SemaphoreSlim"]

    LockL1 --> Healthy{"l2Faulted == false?"}
    Healthy -- Yes --> DistCoord["Recheck L2 & Redis SETNX GetOrCreateAsync"]
    Healthy -- No --> RunOrigin["Execute Origin Factory Once"]
    DistCoord -- Success --> WriteL1["Write L1 Entry"] --> RetComputed["Return Value"]
    DistCoord -- L2 Fault --> RunOrigin
    RunOrigin --> WriteL1
```

---

### 7.3 Diagram 3: Runtime Component Interaction (Sequence Diagram)
```mermaid
sequenceDiagram
    autonumber
    participant App as Application Service
    participant Tenant as TenantPartitionedCacheProvider
    participant Hybrid as HybridCacheProvider
    participant L1 as MemoryCacheProvider
    participant L2 as RedisCacheProvider
    participant DB as Origin Database

    App->>Tenant: GetOrCreateAsync("invoice:42", factory)
    Tenant->>Tenant: ResolveRequiredEscapedTenantId() (Fail-Closed)
    Tenant->>Hybrid: GetOrCreateAsync("tenant:acme:invoice:42", factory)
    Hybrid->>L1: GetAsync + ExistsAsync
    L1-->>Hybrid: Miss
    Hybrid->>L2: GetAsync (UTF-8)
    L2-->>Hybrid: Miss
    Hybrid->>L1: GetOrCreateAsync (Single-Flight Lock)
    L1->>L2: GetOrCreateAsync (SETNX Lease)
    L2->>DB: factory(ct)
    DB-->>L2: InvoiceDto
    L2-->>L1: Persist UTF-8 + Tags in Redis
    L1-->>Hybrid: Persist in L1 + Striped Tag Index
    Hybrid-->>Tenant: Result.Success(InvoiceDto)
    Tenant-->>App: Result.Success(InvoiceDto)
```

---

### 7.4 Diagram 4: Core Contracts & Options Hierarchy (Class Diagram)
```mermaid
classDiagram
    class ICacheProvider {
        <<interface>>
        +GetAsync~T~(key, ct) Task~Result~T?~~
        +GetOrCreateAsync~T~(key, factory, options, ct) Task~Result~T~~
        +SetAsync~T~(key, value, options, ct) Task~Result~bool~~
        +RemoveAsync(key, ct) Task~Result~bool~~
        +RemoveByPrefixAsync(prefix, ct) Task~Result~bool~~
        +ExistsAsync(key, ct) Task~Result~bool~~
        +GetManyAsync~T~(keys, ct) Task~Result~IReadOnlyDictionary~~
        +SetManyAsync~T~(items, options, ct) Task~Result~bool~~
        +RemoveManyAsync(keys, ct) Task~Result~long~~
        +ExpireAsync(key, ttl, ct) Task~Result~bool~~
        +RefreshAsync(key, ct) Task~Result~bool~~
    }

    class ITaggedCacheProvider {
        <<interface>>
        +SetWithTagsAsync~T~(key, value, tags, options, ct) Task~Result~bool~~
        +RemoveByTagAsync(tag, ct) Task~Result~bool~~
        +RemoveByTagsAsync(tags, ct) Task~Result~bool~~
    }

    class CacheEntryOptions {
        +TimeSpan? AbsoluteExpirationRelativeToNow
        +TimeSpan? SlidingExpiration
        +TimeSpan? FailSafeMaxStale
        +IReadOnlyCollection~string~? Tags
    }

    class HybridCacheEntryOptions {
        +TimeSpan? LocalCacheDuration
        +TimeSpan? DistributedCacheDuration
    }

    ICacheProvider <|-- ITaggedCacheProvider
    CacheEntryOptions <|-- HybridCacheEntryOptions
    ITaggedCacheProvider <|.. MemoryCacheProvider
    ITaggedCacheProvider <|.. HybridCacheProvider
    ITaggedCacheProvider <|.. MicrosoftHybridCacheProvider
    ITaggedCacheProvider <|.. TenantPartitionedCacheProvider
    ITaggedCacheProvider <|.. RedisCacheProvider
```

---

### 7.5 Diagram 5: Clean Architecture Dependency Direction
```mermaid
flowchart TB
    subgraph Presentation ["Presentation Layer"]
        Api["Minimal API / Worker / gRPC"]
    end

    subgraph Application ["Application Layer"]
        QueryHandler["CQRS Query Handler"]
        CommandHandler["CQRS Command Handler"]
        Ports["ICacheProvider / ITaggedCacheProvider / ICacheInvalidator"]
    end

    subgraph Infrastructure ["Infrastructure Layer"]
        CoreImpl["MemoryCacheProvider / HybridCacheProvider / TenantPartitionedCacheProvider"]
        RedisImpl["RedisCacheProvider (StackExchange.Redis)"]
    end

    Api --> QueryHandler
    Api --> CommandHandler
    QueryHandler --> Ports
    CommandHandler --> Ports
    CoreImpl ..|> Ports
    RedisImpl ..|> Ports
```

---

### 7.6 Diagram 6: Error Handling, Cancellation & Fail-Closed Invalidations
```mermaid
flowchart TD
    Op["Redis Operation"] --> Exec{"Redis Healthy?"}
    Exec -- Yes --> Parse{"Valid UTF-8 JSON?"}
    Parse -- Yes --> Ok["Result.Success(Value)"]
    Parse -- Corrupt Payload --> DeserErr["Result.Failure(Cache.Redis.DeserializationFailed)"]

    Exec -- "RedisException / Timeout" --> CancelCheck{"CancellationToken Cancelled?"}
    CancelCheck -- Yes --> ThrowOce["Throw OperationCanceledException (Never Swallowed)"]
    CancelCheck -- No --> Retry{"Attempt < MaxRetries?"}
    Retry -- Yes --> Backoff["Full-Jitter Exponential Backoff"] --> Exec
    Retry -- No --> Mode{"Read with FailOpen?"}
    Mode -- "Read & FailOpen=true" --> DegradeMiss["Result.Success(default) + cache.errors"]
    Mode -- "Write / Removal / FailOpen=false" --> ConnErr["Result.Failure(Cache.Redis.ConnectionFailed)"]
```

---

### 7.7 Diagram 7:Bounded L1 TTL Coherence Across Cluster Nodes (ADR-006)
```mermaid
sequenceDiagram
    autonumber
    participant NodeA as Service Replica A
    participant Redis as Redis L2
    participant NodeB as Service Replica B

    NodeA->>Redis: RemoveByTagAsync("catalog:pricing")
    Redis->>Redis: Evict tagged keys & metadata (Lua / Slot-Safe)
    NodeA->>NodeA: Evict local L1 tag bucket immediately
    Note over NodeB: Node B L1 entry expires within LocalCacheDuration / DefaultLocalPromotionDuration (<=30s)
    NodeB->>Redis: Next L1 miss reads fresh state from Redis L2
```

---

### 7.8 Diagram 8: Package Dependency Graph
```mermaid
graph LR
    Core["EricksonLopez.Caching v2.0.0 (net10.0)"]
    Redis["EricksonLopez.Caching.Redis v2.0.0 (net10.0)"]
    Result["EricksonLopez.Result 4.0.0"]
    MsHybrid["Microsoft.Extensions.Caching.Hybrid 10.11.1"]
    SERedis["StackExchange.Redis 3.3.0"]

    Redis --> Core
    Redis --> SERedis
    Core --> Result
    Core --> MsHybrid
```
