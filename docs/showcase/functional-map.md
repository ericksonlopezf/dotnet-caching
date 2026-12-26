# Functional Map & Invariant Model — `EricksonLopez.Caching`

> **Architectural Archetype**: **Archetype II — Mediation, Cross-Cutting State, Security, Resilience & Data**
> **Target Runtime**: `.NET 10.0 LTS` (`net10.0`)
> **Packages**: `EricksonLopez.Caching`, `EricksonLopez.Caching.Redis`

---

## 1. End-to-End Archetype II Transition Pipeline

```mermaid
flowchart LR
    S1["1. Application Entry & Tenant Context Resolution (TenantPartitionedCacheProvider)"]
    S2["2. Precondition Guard & Key Validation (ValidateKey / ThrowIfNullOrWhiteSpace)"]
    S3["3. Single-Flight Lease Acquisition (L1 SemaphoreSlim / Redis SETNX)"]
    S4["4. Core Execution & Tiered Storage (L1 Memory / L2 Redis / Hybrid)"]
    S5["5. Structured Telemetry & Result Wrapping (CacheDiagnostics / Result&lt;T&gt;)"]
    S6["6. Deterministic Release, Tag/Prefix Eviction & Disposal"]

    S1 --> S2 --> S3 --> S4 --> S5 --> S6
```

### Per-Transition Contracts

| Stage | Input Type | Responsible Component | Observable Mutation / Side Effect | Output Type |
|---|---|---|---|---|
| **1. Entry & Tenant Resolution** | Logical `string key`, `Func<string?> tenantIdResolver` | `TenantPartitionedCacheProvider` | Resolves tenant ID, URI-escapes segment (`Uri.EscapeDataString`), prefixes `tenant:{escaped}:{key}` and `tenant:{escaped}:tag:{tag}`. Throws `InvalidOperationException` if null/whitespace. | Partitioned `string key` / `CacheEntryOptions?` |
| **2. Precondition Guard** | `string key` / `prefix` / `tag` / `TimeSpan` | `CacheEntryOptions`, `RedisCacheProvider.ValidateKey`, `CacheInvalidator` | Rejects `null`, empty, or whitespace prefixes/tags, reserved Redis suffixes (`:__lock`, `:__tags`, `:__sliding`, `tag:`), and durations `<= 0` or `> 3650d`. | Validated call or guard `Exception` / `Error` |
| **3. Resource / Lease Acquisition** | `string key`, `CancellationToken` | `MemoryCacheProvider.LockHolder`, `RedisCacheProvider` | Coalesces concurrent misses on per-key `SemaphoreSlim` (L1) and `SETNX` token lease (`Guid.CreateVersion7`) with jittered polling (L2); records `cache.stampedes_prevented`. | Exclusive single-flight leader execution |
| **4. Core Execution & Storage** | `Func<CancellationToken, Task<T>>`, `ICacheSerializer` | `MemoryCacheProvider`, `HybridCacheProvider`, `MicrosoftHybridCacheProvider`, `RedisCacheProvider`, `RedisDistributedCache` | Executes origin factory at most once per miss; writes UTF-8 JSON payloads (`JsonSerializerContext` for Native AOT) and bidirectional tag/sliding metadata; promotes L2 hits to L1 with bounded TTL. | `T` value or fail-safe stale entry |
| **5. Telemetry & Result Wrapping** | Execution outcome or `Exception` | `CacheDiagnostics`, `EricksonLopez.Result` | Starts `ActivitySource` span (redacting `cache.key` unless opted in), emits `cache.hits`/`misses`/`errors`/`evictions`, and wraps misses (`Success(default)`) or faults (`Failure(Error)`). | `Task<Result<T>>` / `Task<Result<T?>>` |
| **6. Release, Eviction & Disposal** | `LockHolder`, `key`/`prefix`/`tag`, `IDisposable` | `CacheInvalidator`, Lua scripts (`UNLINK`), `DisposeAsync` | Releases Redis lock via Lua token check (`DEL`), unlinks keys/tags via Lua or Cluster slot iteration, stops L1 cleanup timer, and enforces `ObjectDisposedException` post-disposal. | `Task<Result<bool>>` / `Task<Result<long>>` |

---

## 2. Five Formal Invariant Axes

1. **Caller Preconditions**:
   - `key` and `factory` cannot be `null` (`ArgumentNullException`).
   - `prefix` and `tag` cannot be `null`, empty, or whitespace (`ArgumentException.ThrowIfNullOrWhiteSpace`), preventing whole-keyspace wipeouts.
   - `RedisCacheProvider` rejects user keys starting with `tag:` or ending with `:__lock`, `:__tags`, or `:__sliding` (`ArgumentException`).
   - Expiration durations must satisfy `TimeSpan.Zero < duration <= CacheEntryOptions.MaxAllowedDuration` (3650 days).
   - `TenantPartitionedCacheProvider` requires a non-empty, non-whitespace tenant identifier (`InvalidOperationException` fail-closed).
2. **Atomicity & Consistency Boundary**:
   - `MemoryCacheProvider` synchronizes `_entries`, `_keyTags`, and `_tagKeys` under 64 striped key locks ordered strictly before per-tag bucket locks (`KeyStripe -> tagSet`), ensuring linearizable tag updates without deadlocks.
   - `RedisCacheProvider` executes lock release (`UnlockLuaScript`), prefix deletion (`PrefixDeletionLuaScript`), and tag deletion (`TagDeletionLuaScript`) atomically on single-endpoint Redis via Lua scripts, falling back to endpoint-aware key/set iteration on clustered multi-endpoint topologies.
   - `HybridCacheProvider` writes L2 before L1 on `SetAsync`, promotes L2 hits to L1 with bounded TTL (`DefaultLocalPromotionDuration = 30s`), and defaults `failOpenOnRemoval` to `false` so distributed removal failures are never masked.
3. **Failure Model (`Result<T>` / `Error` vs. Guard Exceptions)**:
   - Programming contract violations (`ArgumentNullException`, `ArgumentException`, `ArgumentOutOfRangeException`, `ObjectDisposedException`, missing tenant `InvalidOperationException`) and caller cancellation (`OperationCanceledException`) fail fast via exceptions.
   - Expected operational outcomes (cache miss -> `Result<T?>.Success(default)`, factory exceptions -> `Cache.Memory.FactoryFailed` / `Cache.Redis.FactoryFailed` / `Cache.Hybrid.FactoryFailed`, Redis connection/serialization faults -> `Cache.Redis.ConnectionFailed` / `DeserializationFailed` / `SerializationFailed`, invalidation validation -> `Cache.InvalidKey` / `Cache.InvalidPrefix` / `Cache.InvalidTag` / `Cache.TagsNotSupported`) return typed `Result<T>` values.
   - When `FailSafeMaxStale` is active and within the stale grace window, factory failures degrade gracefully to `Result<T>.Success(staleValue)`.
4. **Temporal Semantics (TTLs, Sliding Windows, Leases, Deadlines)**:
   - `CacheEntryOptions` supports relative absolute TTL, sliding inactivity window, and `FailSafeMaxStale` grace window.
   - `HybridCacheEntryOptions` decouples L1 `LocalCacheDuration` from L2 `DistributedCacheDuration` (per ADR-006, bounding cross-node L1 staleness without a Pub/Sub backplane).
   - `RedisCacheProvider` persists `:__sliding` companion keys encoding `sliding_ms:{ms};abs_ticks:{utcTicks}` so sliding refreshes never exceed the absolute deadline ceiling and monotonically extend associated `tag:{tag}` set TTLs (`ttl + 1h`).
   - Distributed single-flight leases use `RedisCacheOptions.LockTimeout` (30s default) with `Guid.CreateVersion7()` ownership tokens and `MaxLockWaitTime` (30s default) jittered spin-waiting.
5. **Safety & Liveness Guarantees Under Concurrency or Partial Partitions**:
   - Under concurrent misses on the same key, `MemoryCacheProvider.LockHolder` uses reference-counted `SemaphoreSlim` locks and `FlightCts` cancellation decoupling: an impatient leader cancelling its `CancellationToken` hands off completion via `CompleteDeferredFlightAsync` while other waiters remain active, ensuring the factory completes once without leaking locks.
   - `RedisCacheProvider` coalesces in-process threads on `_localLocks` ahead of Redis `SETNX` so only one local leader contends on Redis per key.
   - During L2 Redis outages, `HybridCacheProvider` short-circuits repeated L2 probes within a single `GetOrCreateAsync` flow (`l2Faulted = true`), and `RedisCacheOptions.FailOpen` degrades reads (`GetAsync`, `GetManyAsync`, `ExistsAsync`) to misses while always propagating `OperationCanceledException`.

---

## 3. Overall Component Architecture

```mermaid
graph TD
    subgraph Contracts ["Contracts (Abstractions)"]
        ICP["ICacheProvider (11 methods)"]
        ITCP["ITaggedCacheProvider (+3 tag methods)"]
        ICI["ICacheInvalidator (6 methods)"]
        ICS["ICacheSerializer (4 methods)"]
        ITCP -->|extends| ICP
    end

    subgraph CoreImpl ["Core Implementations (EricksonLopez.Caching)"]
        MCP["MemoryCacheProvider (L1 In-Process)"]
        HCP["HybridCacheProvider (L1 + L2 Coordinator)"]
        MHCP["MicrosoftHybridCacheProvider (Microsoft HybridCache)"]
        TCP["TenantPartitionedCacheProvider (Multi-Tenant Decorator)"]
        CI["CacheInvalidator (ICacheInvalidator)"]
        SER["SystemTextJsonCacheSerializer (ICacheSerializer)"]
        HSER["JsonTypeInfoHybridCacheSerializer&lt;T&gt; (AOT)"]
        HSF["SystemTextJsonHybridCacheSerializerFactory (AOT)"]
    end

    subgraph RedisImpl ["Redis Implementations (EricksonLopez.Caching.Redis)"]
        RCP["RedisCacheProvider (L2 Distributed)"]
        RDC["RedisDistributedCache (IBufferDistributedCache)"]
    end

    subgraph Configuration ["Configuration Options"]
        CEO["CacheEntryOptions (TTL, FailSafe, Tags)"]
        HCEO["HybridCacheEntryOptions (LocalTTL, DistributedTTL)"]
        MCO["MemoryCacheOptions (MaxCapacity, Compaction)"]
        RCO["RedisCacheOptions (Connection, Locks, Retry, AOT)"]
    end

    subgraph Diagnostics ["Observability"]
        CD["CacheDiagnostics (OTel Meter + ActivitySource v2.0.0)"]
    end

    subgraph DIReg ["DI Registration Extensions"]
        ME["AddMemoryCacheProvider()"]
        RE["AddRedisCaching() / AddRedisDistributedCache()"]
        HE["AddHybridCache() / AddMicrosoftHybridCache()"]
        TE["AddTenantPartitionedCache()"]
        IE["AddCacheInvalidator()"]
    end

    MCP -->|implements| ITCP
    RCP -->|implements| ITCP
    HCP -->|implements| ITCP
    MHCP -->|implements| ITCP
    TCP -->|implements| ITCP
    CI -->|implements| ICI
    SER -->|implements| ICS
    HSF -->|creates| HSER
    HCP -->|L1 uses| ICP
    HCP -->|L2 uses| ICP
    MHCP -->|L2 uses| RDC
    TCP -->|decorates| ICP
    RCP -->|uses| ICS
    MCP -->|uses| MCO
    RCP -->|uses| RCO
    RDC -->|uses| RCO
    CEO -->|configures| MCP
    CEO -->|configures| RCP
    HCEO -->|configures| HCP
    HCEO -->|configures| MHCP
    CD -->|instruments| MCP
    CD -->|instruments| RCP
    CD -->|instruments| HCP
    CD -->|instruments| MHCP
    ME -->|registers| MCP
    RE -->|registers| RCP
    RE -->|registers| RDC
    HE -->|registers| HCP
    HE -->|registers| MHCP
    TE -->|registers| TCP
    IE -->|registers| CI
```

---

## 4. Primary Flow: `MemoryCacheProvider.GetOrCreateAsync` (Stampede Protection)

```mermaid
sequenceDiagram
    participant App as "Application"
    participant MCP as "MemoryCacheProvider"
    participant Lock as "LockHolder (SemaphoreSlim)"
    participant Store as "ConcurrentDictionary Entries"
    participant Factory as "Origin Factory"
    participant Diag as "CacheDiagnostics"

    App->>MCP: "GetOrCreateAsync(key, factory, options, ct)"
    MCP->>Store: "TryGetValue(key)"
    alt "Cache HIT (not expired)"
        Store-->>MCP: "MemoryCacheEntry (value)"
        MCP->>Diag: "RecordHit(memory, GetOrCreateAsync)"
        MCP-->>App: "Result.Success(value)"
    else "Cache MISS"
        MCP->>Lock: "WaitAsync(ct) [single-flight begins]"
        MCP->>Store: "TryGetValue(key) [double-check]"
        alt "Populated by preceding leader"
            Store-->>MCP: "MemoryCacheEntry (value)"
            MCP->>Diag: "RecordStampedePrevented(memory)"
            MCP-->>App: "Result.Success(value)"
        else "Still missing — leader executes factory"
            MCP->>Factory: "invoke(flightCts.Token)"
            alt "Factory succeeds"
                Factory-->>MCP: "T value"
                MCP->>Store: "SetAsync(key, value, options)"
                MCP-->>App: "Result.Success(value)"
            else "Factory throws + FailSafe active"
                Factory-->>MCP: "throws Exception"
                MCP->>Store: "IsWithinStaleWindow(now)"
                Store-->>MCP: "stale MemoryCacheEntry"
                MCP->>Diag: "RecordHit(memory, fail-safe)"
                MCP-->>App: "Result.Success(staleValue)"
            else "Factory throws (no fail-safe)"
                Factory-->>MCP: "throws Exception"
                MCP->>Diag: "RecordError(memory, FACTORY_FAILED)"
                MCP-->>App: "Result.Failure(Cache.Memory.FactoryFailed)"
            end
        end
        MCP->>Lock: "ReleaseAndUnrefLock(key)"
    end
```

---

## 5. Multi-Tier Hybrid Flow: `HybridCacheProvider.GetAsync`

```mermaid
sequenceDiagram
    participant App as "Application"
    participant HCP as "HybridCacheProvider"
    participant L1 as "MemoryCacheProvider (L1)"
    participant L2 as "RedisCacheProvider (L2)"

    App->>HCP: "GetAsync(key)"
    HCP->>L1: "GetAsync + ExistsAsync"
    alt "L1 HIT"
        L1-->>HCP: "Result.Success(value)"
        HCP-->>App: "Result.Success(value)"
    else "L1 MISS"
        L1-->>HCP: "Miss"
        HCP->>L2: "GetAsync + ExistsAsync"
        alt "L2 HIT"
            L2-->>HCP: "Result.Success(value)"
            HCP->>L1: "SetAsync(key, value, DefaultLocalPromotionDuration)"
            HCP-->>App: "Result.Success(value)"
        else "L2 MISS or L2 Faulted"
            L2-->>HCP: "Miss / Fault"
            HCP-->>App: "Result.Success(default)"
        end
    end
```

---

## 6. Multi-Tenant Key & Tag Isolation: `TenantPartitionedCacheProvider`

```mermaid
sequenceDiagram
    participant AppA as "Tenant A Caller"
    participant AppB as "Tenant B Caller"
    participant TCP as "TenantPartitionedCacheProvider"
    participant Resolver as "Func<string?> tenantIdResolver"
    participant Inner as "ICacheProvider"

    AppA->>TCP: "SetAsync(config, value)"
    TCP->>Resolver: "ResolveRequiredEscapedTenantId()"
    Resolver-->>TCP: "tenant-a"
    TCP->>Inner: "SetAsync(tenant:tenant-a:config, value)"
    Inner-->>TCP: "Result.Success(true)"
    TCP-->>AppA: "Result.Success(true)"

    AppB->>TCP: "GetAsync(config)"
    TCP->>Resolver: "ResolveRequiredEscapedTenantId()"
    Resolver-->>TCP: "tenant-b"
    TCP->>Inner: "GetAsync(tenant:tenant-b:config)"
    Inner-->>TCP: "Result.Success(null)"
    TCP-->>AppB: "Result.Success(null)"
```

---

## 7. Command-Side Tag Invalidation: `CacheInvalidator.InvalidateByTagAsync`

```mermaid
sequenceDiagram
    participant App as "Application"
    participant CI as "CacheInvalidator"
    participant ICP as "ICacheProvider"
    participant ITCP as "ITaggedCacheProvider"

    App->>CI: "InvalidateByTagAsync(catalog)"
    CI->>CI: "Validate non-whitespace tag"
    CI->>ICP: "Check (is ITaggedCacheProvider)"
    alt "Implements ITaggedCacheProvider"
        CI->>ITCP: "RemoveByTagAsync(catalog)"
        ITCP-->>CI: "Result.Success(bool)"
        CI-->>App: "Result.Success(bool)"
    else "Does not implement ITaggedCacheProvider"
        CI-->>App: "Result.Failure(Cache.TagsNotSupported)"
    end
```

---

## 8. Distributed Stampede Protection: `RedisCacheProvider.GetOrCreateAsync`

```mermaid
sequenceDiagram
    participant App as "Application Instance"
    participant RCP as "RedisCacheProvider"
    participant Local as "Local LockHolder"
    participant Redis as "Redis Server"
    participant Factory as "Origin Factory"

    App->>RCP: "GetOrCreateAsync(product:1, factory)"
    RCP->>Redis: "GET instance:product:1"
    alt "Redis HIT"
        Redis-->>RCP: "UTF-8 JSON payload"
        RCP-->>App: "Result.Success(value)"
    else "Redis MISS"
        RCP->>Local: "WaitAsync() [in-process coalescing]"
        RCP->>Redis: "SET instance:product:1:__lock token NX EX LockTimeout"
        alt "Distributed Lock Acquired"
            Redis-->>RCP: "OK"
            RCP->>Redis: "GET instance:product:1 [double-check]"
            alt "Still missing"
                RCP->>Factory: "invoke(ct)"
                Factory-->>RCP: "T value"
                RCP->>Redis: "SET instance:product:1 payload EX ttl"
            end
            RCP->>Redis: "EVAL UnlockLuaScript (atomic DEL if token matches)"
            RCP-->>App: "Result.Success(value)"
        else "Lock held by remote instance"
            Redis-->>RCP: "nil"
            RCP->>RCP: "Wait jittered LockRetryInterval up to MaxLockWaitTime"
            RCP->>Redis: "GET instance:product:1 [poll]"
            Redis-->>RCP: "payload or fallback factory execution"
            RCP-->>App: "Result.Success(value)"
        end
        RCP->>Local: "Release()"
    end
```

---

## 9. Cache Entry Lifecycle State Machine

```mermaid
stateDiagram-v2
    [*] --> Valid : "SetAsync / GetOrCreateAsync"
    Valid --> Valid : "RefreshAsync or Sliding Read (TTL extended)"
    Valid --> Stale : "AbsoluteExpiration or SlidingExpiration elapsed"
    Stale --> Valid : "GetOrCreateAsync (factory succeeds)"
    Stale --> StaleServing : "GetOrCreateAsync (factory fails within FailSafeMaxStale)"
    StaleServing --> [*] : "FailSafeMaxStale elapsed (RemoveExpiredEntries)"
    Valid --> [*] : "RemoveAsync / RemoveByPrefixAsync / RemoveByTagAsync"
    Valid --> [*] : "ExpireAsync TTL elapsed or MaxCapacity LRU compaction"
```

---

## 10. Package Dependency & Implementation Graph

```mermaid
graph LR
    subgraph CorePkg ["EricksonLopez.Caching"]
        MCP["MemoryCacheProvider"] --> ICP["ICacheProvider"]
        MCP --> ITCP["ITaggedCacheProvider"]
        HCP["HybridCacheProvider"] --> ITCP
        MHCP["MicrosoftHybridCacheProvider"] --> ITCP
        TCP["TenantPartitionedCacheProvider"] --> ITCP
        CI["CacheInvalidator"] --> ICI["ICacheInvalidator"]
        SER["SystemTextJsonCacheSerializer"] --> ICS["ICacheSerializer"]
        HSF["SystemTextJsonHybridCacheSerializerFactory"] --> HSER["JsonTypeInfoHybridCacheSerializer&lt;T&gt;"]
        MCP --> MCO["MemoryCacheOptions"]
        MCP --> CEO["CacheEntryOptions"]
        HCP --> HCEO["HybridCacheEntryOptions"]
    end

    subgraph RedisPkg ["EricksonLopez.Caching.Redis"]
        RCP["RedisCacheProvider"] --> ITCP
        RCP --> ICS
        RCP --> RCO["RedisCacheOptions"]
        RDC["RedisDistributedCache"] --> RCO
    end

    subgraph ResultPkg ["EricksonLopez.Result"]
        RES["Result&lt;T&gt;"]
    end

    ICP --> RES
    ICI --> RES
```

---

## 11. Eviction Reasons (`CacheDiagnostics.RecordEviction`)

```mermaid
flowchart TD
    Eviction["Eviction Triggered"]
    Eviction --> R1["expired — GetAsync / GetManyAsync lazy check"]
    Eviction --> R2["capacity_compaction — MaxCapacity LRU compaction"]
    Eviction --> R3["prefix — RemoveByPrefixAsync"]
    Eviction --> R4["tag — RemoveByTagAsync / RemoveByTagsAsync"]
    Eviction --> R5["explicit — RemoveAsync"]
    Eviction --> R6["explicit_bulk — RemoveManyAsync"]
    Eviction --> R7["expired_sweep — RemoveExpiredEntries timer or manual sweep"]
    R1 --> CD["CacheDiagnostics.RecordEviction"]
    R2 --> CD
    R3 --> CD
    R4 --> CD
    R5 --> CD
    R6 --> CD
    R7 --> CD
```
