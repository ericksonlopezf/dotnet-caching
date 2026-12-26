# Changelog

All notable changes to the `EricksonLopez.Caching` ecosystem will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [Unreleased]

## [2.0.0] - 2026-12-26
### Breaking Changes

- **BC-012: Reserved Redis Key Namespace Prefix (`tag:`) and Suffixes (`:__lock`, `:__tags`, `:__sliding`) Rejected in `RedisCacheProvider.ValidateKey` (`FIND-CRIT-003`)**
  - **Component**: `RedisCacheProvider.ValidateKey` (`src/EricksonLopez.Caching.Redis/RedisCacheProvider.cs:1464-1495`)
  - **Previous State**: `ValidateKey` allowed user keys starting with `"tag:"` or ending with `":__lock"`, `":__tags"`, or `":__sliding"`, permitting collisions with internal Redis metadata keys.
  - **Current State**: `ValidateKey` throws `ArgumentException` if a user cache key starts with `"tag:"` or ends with `":__lock"`, `":__tags"`, or `":__sliding"` (case-insensitive ordinal comparison).
  - **Impact**: Callers passing cache keys that collide with reserved internal Redis metadata prefixes or suffixes receive `ArgumentException`.
  - **Migration**: Avoid starting cache keys with `"tag:"` or ending them with `":__lock"`, `":__tags"`, or `":__sliding"`.
    ```csharp
    // Before: Permitted user keys colliding with internal metadata
    using EricksonLopez.Caching;

    await redisCache.SetAsync("tag:orders", value, options);

    // After: Avoid reserved prefix "tag:" and internal suffixes
    using EricksonLopez.Caching;

    await redisCache.SetAsync("orders:item-42", value, options);
    ```

- **BC-013: URL-Encoded Tenant and Tag Key Segments in `TenantPartitionedCacheProvider` (`FIND-CRIT-002`)**
  - **Component**: `TenantPartitionedCacheProvider` (`src/EricksonLopez.Caching/TenantPartitionedCacheProvider.cs:265-285`)
  - **Previous State**: `TenantPartitionedCacheProvider` interpolated raw `tenantId` and `tag` strings directly (`$"tenant:{tenantId}:{key}"`), allowing colon-containing tenant IDs to forge cross-tenant keys.
  - **Current State**: Encodes `tenantId` and `tag` segments with `Uri.EscapeDataString` before constructing partitioned keys and tags.
  - **Impact**: Tenants whose `tenantId` contains reserved URI characters (such as `:`, `/`, or spaces) now map to URL-encoded Redis/Memory key prefixes.
  - **Migration**: When inspecting raw underlying cache keys in tests or diagnostics, match against `Uri.EscapeDataString(tenantId)`.
    ```csharp
    // Before: Colon characters in tenantId allowed cross-tenant key forgery
    // tenantId = "t1:admin" -> "tenant:t1:admin:key"

    // After: Tenant ID segments are URL-encoded
    using EricksonLopez.Caching;

    // tenantId = "t1:admin" -> "tenant:t1%3Aadmin:key"
    var provider = new TenantPartitionedCacheProvider(innerCache, "t1:admin");
    ```

- **BC-014: Eager Property Range Validation on `RedisCacheOptions` (`FIND-MED-006`)**
  - **Component**: `RedisCacheOptions` (`src/EricksonLopez.Caching.Redis/RedisCacheOptions.cs:55-120`)
  - **Previous State**: `RedisCacheOptions` properties (`DefaultAbsoluteExpiration`, `LockTimeout`, `MaxRetries`, `RetryDelay`) accepted negative or zero values without throwing at configuration time.
  - **Current State**: Property setters enforce strictly positive durations (`<= 3650` days, `CacheEntryOptions.MaxAllowedDuration`) and `MaxRetries >= 0`, throwing `ArgumentOutOfRangeException` immediately on invalid values.
  - **Impact**: Configuring negative or zero durations or negative `MaxRetries` on `RedisCacheOptions` throws `ArgumentOutOfRangeException` at startup.
  - **Migration**: Supply positive `TimeSpan` values for `RedisCacheOptions` durations and a non-negative integer for `MaxRetries`.
    ```csharp
    // Before: Accepted negative or zero durations without startup validation
    using System;
    using EricksonLopez.Caching.Redis;

    var options = new RedisCacheOptions { DefaultAbsoluteExpiration = TimeSpan.FromSeconds(-10) };

    // After: Eager validation throws ArgumentOutOfRangeException at startup
    using System;
    using EricksonLopez.Caching.Redis;

    var options = new RedisCacheOptions { DefaultAbsoluteExpiration = TimeSpan.FromMinutes(10) };
    ```

- **BC-015: Fail-Closed Multi-Tenant Context Enforcement in `TenantPartitionedCacheProvider` (`CACH-TENANT-0001`)**
  - **Component**: `TenantPartitionedCacheProvider` (`src/EricksonLopez.Caching/TenantPartitionedCacheProvider.cs:260-280`)
  - **Previous State**: When `tenantIdResolver` returned `null`, `""`, or whitespace, `TenantPartitionedCacheProvider` silently fell back to a shared `"default:"` / `"default:tag:"` namespace across unauthenticated or misconfigured requests.
  - **Current State**: Fails closed by throwing `InvalidOperationException` whenever the resolved tenant identifier is `null`, empty, or whitespace, and provides `ClearCurrentTenantAsync` for tenant-scoped eviction.
  - **Impact**: Background workers or unauthenticated pipelines resolving `TenantPartitionedCacheProvider` without an active tenant context throw `InvalidOperationException` instead of sharing `"default:*"`.
  - **Migration**: Always populate an explicit tenant identifier (for example, `"system"` for non-tenant background jobs) or resolve the non-partitioned inner provider for global cache keys.
    ```csharp
    // Before (1.0.0 fell back silently to "default:*" when resolver returned null/whitespace)
    using EricksonLopez.Caching;

    var partitioned = new TenantPartitionedCacheProvider(innerCache, () => null);

    // After (2.0.0 fails closed with InvalidOperationException unless a valid tenant ID is supplied)
    using EricksonLopez.Caching;

    var partitioned = new TenantPartitionedCacheProvider(innerCache, () => currentContext.TenantId ?? "system");
    ```

- **BC-016: Fail-Closed Distributed Removal Default & Bounded L1 Promotion in `HybridCacheProvider` (`CACH-HYB-0001`, `CACH-HYB-0002`, `CACH-HYB-0003`)**
  - **Component**: `HybridCacheProvider` (`src/EricksonLopez.Caching/HybridCacheProvider.cs:25-70`)
  - **Previous State**: The 2-argument `HybridCacheProvider(localCache, distributedCache)` constructor defaulted to `failOpenOnRemoval: true`, reported `Result.Success(true)` even when L2 removal failed or keys were absent, and promoted L2 hits into L1 with `options: null` (infinite L1 retention).
  - **Current State**: Defaults `failOpenOnRemoval` to `false`, assigns a bounded L1 TTL (`DefaultLocalPromotionDuration = 30s`, configurable via 4-argument constructor) on L2-to-L1 promotions, propagates `ArgumentException` preconditions without degrading them as L2 network errors, short-circuits cascading L2 retries during outages, and returns accurate removal booleans/counts.
  - **Impact**: Callers tolerating best-effort L2 invalidations during Redis outages must explicitly pass `failOpenOnRemoval: true`.
  - **Migration**: Pass `failOpenOnRemoval: true` explicitly only for non-sensitive workloads where stale L2 data after a failed removal is acceptable.
    ```csharp
    // Before (1.0.0 defaulted to failOpenOnRemoval: true and unbounded L1 promotion)
    using EricksonLopez.Caching;

    var hybrid = new HybridCacheProvider(l1Cache, l2Cache);

    // After (2.0.0 defaults to fail-closed removal; opt in explicitly if stale tolerance is intended)
    using System;
    using EricksonLopez.Caching;

    var hybrid = new HybridCacheProvider(
        l1Cache,
        l2Cache,
        failOpenOnRemoval: true,
        defaultLocalPromotionDuration: TimeSpan.FromSeconds(30));
    ```

- **BC-017: OpenTelemetry `cache.key` PII Redaction by Default, `ActivitySource` v2.0.0 & `StartActivity` Signature (`CACH-OBS-0001`)**
  - **Component**: `CacheDiagnostics` (`src/EricksonLopez.Caching/CacheDiagnostics.cs:28-96`)
  - **Previous State**: Emitted raw cache keys unconditionally in the `cache.key` span tag under instrument version `"1.0.0"`, and exposed `StartActivity(string operation, string provider, string key)`.
  - **Current State**: Updates `ActivitySource` and `Meter` version to `"2.0.0"`, defaults `CacheDiagnostics.IncludeSensitiveKeyTags` to `false` (emitting `"[redacted]"` unless explicitly opted in), and updates `StartActivity` to `StartActivity(string operation, string provider, string key, bool? includeSensitiveKey = null)`.
  - **Impact**: Distributed trace queries filtering on raw `cache.key` values see `"[redacted]"` unless opted in, and pre-compiled assemblies calling the 3-parameter `StartActivity` method throw `MissingMethodException` until recompiled.
  - **Migration**: Recompile callers invoking `CacheDiagnostics.StartActivity`, update telemetry filters to version `"2.0.0"`, and set `CacheDiagnostics.IncludeSensitiveKeyTags = true` only when keys are guaranteed free of PII/secrets.
    ```csharp
    // Before (1.0.0 emitted raw keys by default and used 3-arg StartActivity)
    using EricksonLopez.Caching;

    using var activity = CacheDiagnostics.StartActivity("get", "memory", "user:alice@example.com");

    // After (2.0.0 redacts cache.key by default; recompile or pass includeSensitiveKey explicitly)
    using EricksonLopez.Caching;

    CacheDiagnostics.IncludeSensitiveKeyTags = true; // Only when keys contain no PII
    using var activity = CacheDiagnostics.StartActivity("get", "memory", "catalog:item-42", includeSensitiveKey: false);
    ```

- **BC-018: Abstract `ICacheProvider.ExistsAsync` & `ICacheInvalidator.InvalidateAsync` Contracts (`CACH-API-0001`)**
  - **Component**: `ICacheProvider`, `ICacheInvalidator` (`src/EricksonLopez.Caching/ICacheProvider.cs:240`, `src/EricksonLopez.Caching/ICacheInvalidator.cs:21`)
  - **Previous State**: Default interface methods returned `Success(false)` for `ExistsAsync`, `Success(true)` for `InvalidateAsync`, and `Success(0)` for `InvalidateManyAsync`, and swallowed `Result.Failure` in batch DIMs.
  - **Current State**: `ExistsAsync` and `InvalidateAsync` are explicit interface requirements without default implementations; `InvalidateManyAsync` delegates to `InvalidateAsync`, and all batch DIMs propagate `Result.Failure`.
  - **Impact**: Custom implementations of `ICacheProvider` fail compilation (`CS0535`) until `ExistsAsync` is implemented, and custom implementations of `ICacheInvalidator` fail compilation (`CS0535`) until `InvalidateAsync` is implemented.
  - **Migration**: Implement `ExistsAsync` on custom `ICacheProvider` types and `InvalidateAsync` on custom `ICacheInvalidator` types.
    ```csharp
    // Before (1.0.0 permitted omitting ExistsAsync / InvalidateAsync via permissive DIMs)
    using EricksonLopez.Caching;

    public sealed class CustomInvalidator : ICacheInvalidator
    {
        // Relied on default InvalidateAsync returning Result<bool>.Success(true)
    }

    // After (2.0.0 requires explicit implementation)
    using System.Threading;
    using System.Threading.Tasks;
    using EricksonLopez.Caching;
    using EricksonLopez.Result;

    public sealed class CustomInvalidator : ICacheInvalidator
    {
        public Task<Result<bool>> InvalidateAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));
    }
    ```

- **BC-019: `EricksonLopez.Result` Dependency Upgraded from `3.0.0` to `4.0.0`**
  - **Component**: `EricksonLopez.Caching`, `EricksonLopez.Caching.Redis` (`Directory.Packages.props:10`)
  - **Previous State**: Referenced `EricksonLopez.Result 3.0.0`, exposing `Result<T>` and `Result<bool>` across `ICacheProvider`, `ICacheInvalidator`, and provider implementations.
  - **Current State**: Upgraded dependency pin to `EricksonLopez.Result 4.0.0` (strong-name signed with `PublicKeyToken=a4425c611138eb79`), propagating `Result 4.0.0` contract changes to all callers.
  - **Impact**: Consuming projects pinned to `EricksonLopez.Result 3.x` fail restore (`NU1605`) or observe binary contract mismatches until upgraded to `4.0.0`.
  - **Migration**: Upgrade `EricksonLopez.Result` to `4.0.0` in `Directory.Packages.props` or project references and recompile cleanly.
    ```xml
    <!-- Before (Directory.Packages.props) -->
    <PackageVersion Include="EricksonLopez.Result" Version="3.0.0" />

    <!-- After (Directory.Packages.props) -->
    <PackageVersion Include="EricksonLopez.Result" Version="4.0.0" />
    ```

- **BC-020: Pure `.NET 10 LTS` (`net10.0`) Target Framework Baseline**
  - **Component**: `Directory.Build.props:19`, `src/EricksonLopez.Caching/EricksonLopez.Caching.csproj:5`, `src/EricksonLopez.Caching.Redis/EricksonLopez.Caching.Redis.csproj:5`
  - **Previous State**: Both NuGet packages multi-targeted `net8.0;net9.0;net10.0`.
  - **Current State**: Standardized exclusively on `net10.0` (C# 14, `AnalysisLevel=10.0-recommended`, `Microsoft.Extensions.Caching.Hybrid 10.11.1`, `Microsoft.Extensions.* 10.0.16`), dropping `net8.0` and `net9.0`.
  - **Impact**: Projects targeting `net8.0` or `net9.0` cannot restore or reference `EricksonLopez.Caching 2.0.0` packages (`NU1202`).
  - **Migration**: Upgrade consuming applications to `net10.0` before adopting `2.0.0`.
    ```xml
    <!-- Before (.csproj targeting legacy TFMs) -->
    <TargetFrameworks>net8.0;net9.0</TargetFrameworks>

    <!-- After (.csproj targeting .NET 10 LTS) -->
    <TargetFramework>net10.0</TargetFramework>
    ```

### Added

- **`ADR-050` Microsoft `HybridCache` Integration (`MicrosoftHybridCacheProvider`)**:
  - Added `MicrosoftHybridCacheProvider` (`ITaggedCacheProvider`) wrapping `Microsoft.Extensions.Caching.Hybrid.HybridCache` on `.NET 10 LTS` (`net10.0`) with L1+L2 stampede protection, `Result<T>` functional control flow, OpenTelemetry `CacheDiagnostics`, bounded tracked-key eviction (`16,384` cap), and multi-tenant isolation via `TenantPartitionedCacheProvider`.
  - Added `JsonTypeInfoHybridCacheSerializer<T>` and `SystemTextJsonHybridCacheSerializerFactory` (`IHybridCacheSerializer<T>` / `IHybridCacheSerializerFactory`) backed by source-generated `JsonSerializerContext` for reflection-free Native AOT serialization.
  - Added `CachingServiceCollectionExtensions.AddMicrosoftHybridCache(...)` returning `IHybridCacheBuilder` while preserving any prior `AddTenantPartitionedCache` wrapping.
  - Added `RedisDistributedCache` (`IBufferDistributedCache` / `IDistributedCache`) and `CachingRedisServiceCollectionExtensions.AddRedisDistributedCache(...)` in `EricksonLopez.Caching.Redis` as an AOT-safe L2 distributed backing store for `Microsoft.Extensions.Caching.Hybrid.HybridCache`.

### Changed

- **Runtime Modernization & Dependency Alignment**: Aligned `Microsoft.Extensions.*` package floors (`10.0.16` / `Microsoft.Extensions.Caching.Hybrid 10.11.1`), upgraded internal critical sections to `System.Threading.Lock` and distributed Redis lock tokens to RFC 9562 `Guid.CreateVersion7()`, and replaced `NetArchTest.Rules` with zero-dependency BCL `System.Reflection` architectural tests.
- **Migration Guide**: Consolidated all `v2.0.0` breaking changes and upgrade recipes into [`docs/migration-v2.md`](docs/migration-v2.md).

---

## [1.0.0] - 2026-09-22

### Breaking Changes

- **BC-001: Strict Precondition Enforcement on Prefix and Tag Invalidation (`RemoveByPrefixAsync`, `RemoveByTagAsync`)**
  - **Component**: `MemoryCacheProvider`, `HybridCacheProvider`, `RedisCacheProvider` (`src/EricksonLopez.Caching/MemoryCacheProvider.cs:375`)
  - **Previous State**: `RemoveByPrefixAsync` only checked `ArgumentNullException.ThrowIfNull(prefix)`, accepting `""` or whitespace and inadvertently wiping the entire keyspace via `StartsWith("")`.
  - **Current State**: Enforces `ArgumentException.ThrowIfNullOrWhiteSpace(prefix)` and `ArgumentException.ThrowIfNullOrWhiteSpace(tag)` across `MemoryCacheProvider`, `HybridCacheProvider`, and `RedisCacheProvider`.
  - **Impact**: Callers passing empty or whitespace strings to `RemoveByPrefixAsync` or `RemoveByTagAsync` now receive `ArgumentException`.
  - **Migration**: Supply a non-whitespace domain prefix (e.g., `"catalog:"`, `"tenant:42:"`) or use `RemoveByTagsAsync` via `ITaggedCacheProvider`.
    ```csharp
    // Before: Empty string wiped entire keyspace via StartsWith("")
    await cache.RemoveByPrefixAsync("");

    // After: Must provide explicit non-empty prefix
    await cache.RemoveByPrefixAsync("catalog:products:");
    ```

- **BC-002: Fault-Tolerant Degraded Consistency Semantics in `HybridCacheProvider.SetAsync`**
  - **Component**: `HybridCacheProvider.SetAsync` (`src/EricksonLopez.Caching/HybridCacheProvider.cs:286`)
  - **Previous State**: Required both L1 and L2 writes to succeed (`l1Set.IsSuccess && l2Set.IsSuccess`), propagating L2 Redis exceptions to callers.
  - **Current State**: Implements graceful degradation (`Result<bool>.Success(l1Set.IsSuccess || l2Set.IsSuccess)`) per ADR-004, recording L2 write faults to the `cache.errors` metric (`"L2_SET_FAILED"`).
  - **Impact**: Callers requiring guaranteed L2 distributed write confirmation on every `SetAsync` call will receive `Result.Success` when L1 succeeds during an L2 outage.
  - **Migration**: Resolve `RedisCacheProvider` directly when strict L2 write confirmation is mandatory, or monitor the `cache.errors` OpenTelemetry metric.
    ```csharp
    // Before: Expected uncaught exception if L2 Redis write failed
    await hybridCache.SetAsync("key", value, options);

    // After: Handles graceful degradation or checks specific L2 provider
    var result = await hybridCache.SetAsync("key", value, options);
    if (result.IsSuccess) { /* L1 or L2 write succeeded */ }
    ```

- **BC-003: `RedisCacheProvider` Lifecycle Disposal Guard (`IDisposable` / `IAsyncDisposable`) Throwing `ObjectDisposedException` (`FIND-HIGH-007`)**
  - **Component**: `RedisCacheProvider` (`src/EricksonLopez.Caching.Redis/RedisCacheProvider.cs:20,261,1021-1062`)
  - **Previous State**: `RedisCacheProvider` did not implement `IDisposable` or `IAsyncDisposable`, leaving internal `SemaphoreSlim` local single-flight locks undisposed and permitting operations after shutdown.
  - **Current State**: Implements `IDisposable` and `IAsyncDisposable` (disposing owned `IConnectionMultiplexer` instances and idle `LockHolder` semaphores) and throws `ObjectDisposedException` on post-disposal `GetOrCreateAsync` lock acquisition.
  - **Impact**: Resolving or invoking a `RedisCacheProvider` instance after DI container or manual disposal throws `ObjectDisposedException`, and custom lifetime wrappers must account for `IDisposable`/`IAsyncDisposable`.
  - **Migration**: Manage `RedisCacheProvider` lifetime via `services.AddRedisCaching()` singleton registration and do not invoke cache operations after host shutdown or provider disposal.
    ```csharp
    // Before: Undisposed semaphore locks and post-disposal calls permitted
    redisCache.Dispose();
    await redisCache.GetAsync<string>("key");

    // After: Manage lifecycle via DI container and avoid post-disposal calls
    // Resolving from container ensures single-flight locks and connections are clean
    await redisCache.GetAsync<string>("key");
    ```

- **BC-004: Native AOT Reflection Safety Constraint on Default JSON Serializer (`SystemTextJsonCacheSerializer.Default`)**
  - **Component**: `SystemTextJsonCacheSerializer` (`src/EricksonLopez.Caching/SystemTextJsonCacheSerializer.cs:22`)
  - **Previous State**: Used unconstrained reflection-based `System.Text.Json` serialization across all deployment modes.
  - **Current State**: Under Native AOT (`PublishAot=true`), reflection serialization is unsupported unless a source-generated `JsonSerializerContext` is configured via `ICacheSerializer` (ADR-002).
  - **Impact**: Native AOT applications using `SystemTextJsonCacheSerializer.Default` without a `JsonSerializerContext` fail serialization at runtime.
  - **Migration**: Define a source-generated `JsonSerializerContext` and configure `opt.Serializer = new SystemTextJsonCacheSerializer(MyJsonContext.Default.Options)` before calling `AddRedisCaching()`.
    ```csharp
    // Before: Reflection-based serialization in Native AOT environments
    services.AddRedisCaching(options => { /* Default serializer */ });

    // After: Configure source-generated JsonSerializerContext for Native AOT
    services.Configure<RedisCacheOptions>(opt =>
        opt.JsonSerializerContext = MyJsonContext.Default);
    ```

- **BC-005: Strict Duration and Ceiling Preconditions in `CacheEntryOptions` and `HybridCacheEntryOptions`**
  - **Component**: `CacheEntryOptions`, `HybridCacheEntryOptions` (`src/EricksonLopez.Caching/CacheEntryOptions.cs:130`)
  - **Previous State**: Property setters and factory methods accepted zero, negative, or multi-year `TimeSpan` values without validation.
  - **Current State**: Enforces `TimeSpan.Zero < duration <= TimeSpan.FromDays(3650)` (`MaxAllowedDuration`), throwing `ArgumentOutOfRangeException` on invalid values.
  - **Impact**: Callers passing `TimeSpan.Zero`, negative durations, or TTLs exceeding 3650 days receive `ArgumentOutOfRangeException`.
  - **Migration**: Configure strictly positive TTL durations up to 3650 days; to evict or skip caching, call `RemoveAsync(key)` instead of setting a zero TTL.
    ```csharp
    // Before: Permitted TimeSpan.Zero to bypass caching
    var options = new CacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.Zero };

    // After: TTL must be strictly positive (0 < duration <= 3650d)
    var options = new CacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) };
    ```

- **BC-006: `MemoryCacheProvider.GetAsync<T>` Stored-`null` Type Guard for Non-Nullable Value Types (`FIND-CRIT-001`)**
  - **Component**: `MemoryCacheProvider.GetAsync<T>` (`src/EricksonLopez.Caching/MemoryCacheProvider.cs:104-120`)
  - **Previous State**: Querying an entry stored with a `null` reference value using a non-nullable value type `T` (such as `int`, `bool`, or `Guid`) could treat the `null` entry as a hit and fabricate `default(T)` (`0`, `false`, `Guid.Empty`).
  - **Current State**: Checks `entry.Value is null && default(T) is null` so `null` entries only match nullable/reference types; querying a stored `null` as a non-nullable struct records a cache miss and returns `default` without hit inflation.
  - **Impact**: Code storing `null` under a key and reading the same key back as a non-nullable struct `T` now observes a cache miss (`cache.misses`) instead of a fabricated struct hit.
  - **Migration**: Query nullable cache entries using `T?` (e.g., `GetAsync<int?>(key)`) when `null` is an expected cached sentinel.
    ```csharp
    // Before: Stored null queried with non-nullable struct returned fabricated default(T)
    var hit = await cache.GetAsync<int>("null-entry-key"); // Returned 0 as hit

    // After: Query stored null as nullable struct or handle cache miss
    var hit = await cache.GetAsync<int?>("null-entry-key"); // Returns null safely
    ```

- **BC-007: Strict Pre-Execution Cancellation Contract Enforcement Across All Providers**
  - **Component**: `MemoryCacheProvider`, `RedisCacheProvider`, `HybridCacheProvider` (`src/EricksonLopez.Caching/MemoryCacheProvider.cs:80`)
  - **Previous State**: Synchronous in-memory lookups in `MemoryCacheProvider.GetAsync` ignored pre-canceled tokens and returned cached entries.
  - **Current State**: All provider operations invoke `cancellationToken.ThrowIfCancellationRequested()` immediately upon entry before inspecting or mutating cache state.
  - **Impact**: Invoking any cache method with a pre-canceled `CancellationToken` throws `OperationCanceledException`.
  - **Migration**: Pass active `CancellationToken` instances or catch `OperationCanceledException` when cancellation is expected.
    ```csharp
    // Before: Pre-cancelled token was ignored by in-memory synchronous reads
    var result = await cache.GetAsync<string>("key", preCancelledToken);

    // After: Pre-cancelled tokens throw OperationCanceledException immediately
    using var cts = new CancellationTokenSource();
    var result = await cache.GetAsync<string>("key", cts.Token);
    ```

- **BC-008: Structured Functional Failure Propagation on Deserialization Failure in `RedisCacheProvider.GetAsync`**
  - **Component**: `RedisCacheProvider.GetAsync` (`src/EricksonLopez.Caching.Redis/RedisCacheProvider.cs:188-199`)
  - **Previous State**: Deserialization exceptions (such as `JsonException`) escaped unhandled from `RedisCacheProvider.GetAsync`.
  - **Current State**: Catches deserialization exceptions, records `cache.errors` (`"DESERIALIZATION_FAILED"`), and returns `Result<T?>.Failure(CacheErrors.DeserializationFailed(key, ex.Message))`.
  - **Impact**: Callers catching `JsonException` around `GetAsync` instead of inspecting `Result<T?>.IsFailure` will no longer enter `catch` blocks.
  - **Migration**: Check `result.IsFailure` and match `result.Error.Code == "Cache.Redis.DeserializationFailed"` to handle corrupt or incompatible payloads.
    ```csharp
    // Before: Unhandled JsonException escaped caller thread
    try { await redisCache.GetAsync<MyDto>("corrupt-key"); }
    catch (JsonException) { /* Handled exception */ }

    // After: Inspect Result failure with Cache.Redis.DeserializationFailed code
    var result = await redisCache.GetAsync<MyDto>("corrupt-key");
    if (result.IsFailure && result.Error.Code == "Cache.Redis.DeserializationFailed") { /* Handle deserialization failure */ }
    ```

- **BC-009: Dependency Injection Service Replacement Guard via `TryAddSingleton` in `AddMemoryCacheProvider`**
  - **Component**: `CachingServiceCollectionExtensions.AddMemoryCacheProvider` (`src/EricksonLopez.Caching/CachingServiceCollectionExtensions.cs:42`)
  - **Previous State**: `AddMemoryCacheProvider()` used `services.AddSingleton(...)`, overwriting prior `ICacheProvider` registrations.
  - **Current State**: Registers `ICacheProvider` and `ITaggedCacheProvider` via `services.TryAddSingleton(...)`.
  - **Impact**: Existing `ICacheProvider` registrations added prior to `AddMemoryCacheProvider()` are preserved rather than overwritten.
  - **Migration**: Register `AddMemoryCacheProvider()` first if it should be the default, or use explicit `services.AddSingleton<ICacheProvider, MemoryCacheProvider>()` to force replacement.
    ```csharp
    // Before: AddMemoryCacheProvider unconditionally replaced existing ICacheProvider
    services.AddSingleton<ICacheProvider, CustomCacheProvider>();
    services.AddMemoryCacheProvider(); // Overwrote CustomCacheProvider

    // After: Preserves previously registered ICacheProvider instances
    services.AddMemoryCacheProvider(); // Preserves prior registration
    ```

- **BC-010: Configurable Distributed Removal Failure Propagation in `HybridCacheProvider` (`failOpenOnRemoval = false`)**
  - **Component**: `HybridCacheProvider` (`src/EricksonLopez.Caching/HybridCacheProvider.cs:363`)
  - **Previous State**: Distributed L2 removal errors in `RemoveManyAsync` and `RemoveByTagAsync` were unconditionally swallowed as `Result<bool>.Success(true)`.
  - **Current State**: Supports `failOpenOnRemoval: false` to propagate distributed L2 invalidation failures as `Result<bool>.Failure(...)`.
  - **Impact**: Consumers configuring `failOpenOnRemoval: false` now receive failed `Result<bool>` outcomes when Redis invalidation fails.
  - **Migration**: Keep `failOpenOnRemoval: true` (default) for graceful degradation, or handle `result.IsFailure` when opting into `failOpenOnRemoval: false`.
    ```csharp
    // Before: L2 removal errors unconditionally swallowed as Success(true)
    await hybridCache.RemoveAsync("key");

    // After: Opt-in to strict failure propagation via failOpenOnRemoval: false
    var strictProvider = new HybridCacheProvider(l1, l2, failOpenOnRemoval: false);
    var result = await strictProvider.RemoveAsync("key");
    ```

- **BC-011: Public Interface Expansion with Default Interface Methods (DIM) in `ICacheProvider` and `ICacheInvalidator`**
  - **Component**: `ICacheProvider`, `ICacheInvalidator` (`src/EricksonLopez.Caching/ICacheProvider.cs:37`)
  - **Previous State**: `ICacheProvider` and `ICacheInvalidator` defined only single-key and prefix/tag primitives.
  - **Current State**: Added `GetManyAsync`, `SetManyAsync`, `RemoveManyAsync`, `ExistsAsync`, `ExpireAsync`, `RefreshAsync`, `InvalidateAsync`, and `InvalidateManyAsync` via default interface methods.
  - **Impact**: Strict interface mocks or reflection-based proxy generators that do not invoke default interface implementations require explicit setups for batch/lifecycle methods.
  - **Migration**: Override batch methods on custom `ICacheProvider` implementations and configure mock setups for any newly invoked batch/lifecycle methods.
    ```csharp
    // Before: Interface exposed only single-item primitives
    await cache.GetAsync<string>("key1");
    await cache.GetAsync<string>("key2");

    // After: Batch operations available directly via DIM
    await cache.GetManyAsync<string>(["key1", "key2"]);
    ```

### Fixed
- **Forensic Audit Remediation Suite (`CACH-*`)**:
  - Fixed `MemoryCacheProvider` concurrent `MaxCapacity` compaction crash (`ICollection.CopyTo` race under LINQ `OrderBy`), post-`Dispose()` `ObjectDisposedException` enforcement, striped bidirectional `_keyTags`/`_tagKeys` synchronization, streaming `RemoveByPrefixAsync` without LOH key snapshots, `ExecutionContext.SuppressFlow()` timer isolation, atomic `Interlocked` `_absoluteExpirationTicks` in `MemoryCacheEntry`, and single-flight leader `CancellationToken` decoupling.
  - Fixed `RedisCacheProvider` monotonic `tag:{tag}` TTL extension during sliding refreshes (`CACH-EXP-0001`), preserved existing non-sliding TTLs during `RefreshAsync` (`CACH-EXP-0002`), propagated `OperationCanceledException` prior to retry/fail-open handling (`CACH-RES-0002`), returned `Cache.Redis.DeserializationFailed` on corrupt payloads in `GetManyAsync` (`CACH-SER-0001`), switched `SystemTextJsonCacheSerializer` path to direct UTF-8 byte payloads (`CACH-MEM-0003`), throttled `_slidingKeys` pruning (`CACH-MEM-0004`), isolated local follower DTO deserialization in `LockHolder` (`CACH-CONC-0003`), removed the 1,000-iteration `SCAN` truncation cap and added Cluster-safe multi-endpoint prefix/tag deletion (`CACH-REDIS-0001`, `CACH-REDIS-0002`), normalized `InstanceName` trailing colons (`CACH-KEY-0001`), and registered `NullLogger<>` fallback in `AddRedisCaching` (`CACH-DI-0002`).
  - Fixed DI composition (`AddTenantPartitionedCache` singleton lifetime compatibility and automatic re-decoration across `AddHybridCache` / `AddRedisCaching`), aligned `EricksonLopez.Result` to published `3.0.0`, replaced `EricksonLopez.snk` with public-only `RSA1` blob + `PublicSign`, and enabled `NuGetAudit` (`NuGetAuditLevel=low`, `NuGetAuditMode=all`).
- **Value-Type Default Hit Detection (`FIND-CRIT-001`)**: Fixed `HybridCacheProvider` and `RedisCacheProvider.GetOrCreateAsync` (`IsNonDefaultValue` + `ExistsAsync` check) so cached default value types (`0`, `false`, `Guid.Empty`) are recognized as valid cache hits rather than triggering redundant factory executions or L2 misses.
- **Distributed Sliding Expiration & Absolute Ceiling (`FIND-HIGH-001`)**: Fixed `RedisCacheProvider` to persist `:__sliding` metadata with optional `;abs_ticks:` ceiling and atomically refresh TTL on `GetAsync` and `RefreshAsync` via Lua without extending past the absolute expiration boundary.
- **In-Process Single-Flight Coalescing in `RedisCacheProvider.GetOrCreateAsync` (`FIND-HIGH-002`)**: Added local `LockHolder` single-flight coalescing ahead of the distributed Redis `SETNX` lock so concurrent threads within the same process coalesce into a single Redis round-trip instead of spinning in retry loops.

### Changed
- **`CacheEntryOptions` Unsealed for Extensibility**:
  - `CacheEntryOptions` changed from `sealed class` to `class` to allow `HybridCacheEntryOptions` to inherit common TTL properties (`AbsoluteExpirationRelativeToNow`, `SlidingExpiration`, `FailSafeMaxStale`, `Tags`).
- **Binary-Compatible Constructor Overloads**:
  - Retained delegating 4-parameter `RedisCacheProvider` and 2-parameter `HybridCacheProvider` constructor overloads alongside newer `TimeProvider` and `failOpenOnRemoval` constructors.
- **Service Registration Enhancements**:
  - `AddMemoryCacheProvider()` now registers the underlying provider as both `ICacheProvider` and `ITaggedCacheProvider`, allowing consumers to resolve tagged invalidation capabilities seamlessly.
- **Distributed Retry Loop with Full Jitter**:
  - `RedisCacheProvider.ExecuteWithRetryAsync` upgraded with exponential backoff and randomized full jitter to prevent retry storms during transient network disconnects.
- **Memory Keyed Synchronization Leak Prevention**:
  - `MemoryCacheProvider` upgraded from unbounded `SemaphoreSlim` allocations to reference-counted `LockHolder` primitives, actively disposing locks when all concurrent waiters complete.

### Added
- **`EricksonLopez.Caching` Core Engine**:
  - `ICacheProvider` contract returning `Result<T>` and `Result<bool>` for robust functional control flow.
  - In-process stampede protection via keyed `SemaphoreSlim` single-flight locking in `MemoryCacheProvider`.
  - Multi-tier coordination in `HybridCacheProvider` combining fast local L1 in-memory cache with distributed L2 Redis cache.
  - Multi-dimensional tag-based invalidation via `ITaggedCacheProvider` with atomic Redis `UNLINK` set cleanup and thread-safe memory indices.
  - Independent L1/L2 time-to-live settings via `HybridCacheEntryOptions` (`LocalCacheDuration`, `DistributedCacheDuration`).
  - Strict precondition safety rejecting null, empty, or whitespace prefixes and tags (`ArgumentException.ThrowIfNullOrWhiteSpace`), preventing inadvertent full cache purges.
  - Built-in fail-safe stale cache serving window (`FailSafeMaxStale`) for resilient fallback during underlying factory delegate failures.
  - Pluggable serialization abstraction via `ICacheSerializer` with `SystemTextJsonCacheSerializer` default implementation and Native AOT source-generated `JsonSerializerContext` support.
  - Domain command invalidation port `ICacheInvalidator` and `CacheInvalidator` implementation, with `AddCacheInvalidator()` dependency injection extensions.
  - In-box OpenTelemetry metric instrumentation via `System.Diagnostics.Metrics` (`Meter`: `"EricksonLopez.Caching"`) tracking `cache.hits`, `cache.misses`, `cache.stampedes_prevented`, `cache.evictions`, and `cache.errors`.
  - OpenTelemetry distributed tracing via `System.Diagnostics.ActivitySource` (`ActivitySourceName = "EricksonLopez.Caching"`) generating standard spans for all cache operations.
  - In-memory cache options via `MemoryCacheOptions` supporting LRU capacity limits (`MaxCapacity`), compaction percentage (`CompactPercentage`), and active background sweeps (`ExpirationScanFrequency`).
  - Active background cache sweeper `MemoryCacheProvider.RemoveExpiredEntries()` for deterministic memory reclamation.
  - Tenant isolation decorator `TenantPartitionedCacheProvider` and `AddTenantPartitionedCache()` extension enforcing multi-tenant keyspace partitioning.
  - Batch operations `GetManyAsync`, `SetManyAsync`, `RemoveManyAsync`, and `InvalidateManyAsync`.
  - Key status inspection: `ExistsAsync`, `ExpireAsync`, and `RefreshAsync`.
  - Strict Native AOT compatibility (`IsAotCompatible=true`, `EnableTrimAnalyzer=true`) with zero reflection across core providers.
  - First-class multi-targeting across `.NET 8.0`, `.NET 9.0`, and `.NET 10.0`.
- **`EricksonLopez.Caching.Redis` Distributed Provider**:
  - High-performance distributed caching on `StackExchange.Redis`.
  - Distributed stampede protection in `RedisCacheProvider.GetOrCreateAsync` via atomic Redis `SETNX` lock leases, random cryptographic token validation, and non-blocking Lua release scripts.
  - Self-contained retry loop governed by `MaxRetries` and `RetryDelay` with full randomized jitter for transient network partitions.
  - Non-blocking prefix deletion using batched Redis Lua scripts (`SCAN` + `UNLINK`).
  - Non-blocking tag deletion using batched Redis Lua scripts (`SMEMBERS` + `UNLINK`).
  - Fail-open resilience mode via `RedisCacheOptions.FailOpen` enabling read fallback to cache miss during Redis cluster outages.
  - Deferred connection multiplexer factory registration via `AddRedisCaching(Func<IServiceProvider, IConnectionMultiplexer>)`.
  - Zero-allocation high-performance structured logging with compile-time `[LoggerMessage]` source generation.
  - Strongly-typed service collection extensions `AddRedisCaching()` with connection string or existing `IConnectionMultiplexer` integration.

[Unreleased]: https://github.com/ericksonlopezf/dotnet-caching/compare/v2.0.0...HEAD
[2.0.0]: https://github.com/ericksonlopezf/dotnet-caching/compare/v1.0.0...v2.0.0
[1.0.0]: https://github.com/ericksonlopezf/dotnet-caching/releases/tag/v1.0.0
