# Performance & Allocation Profile — `EricksonLopez.Caching`

Architectural allocation profiles, stampede coalescing guarantees, and benchmark suite reference for `EricksonLopez.Caching` ([`benchmarks/EricksonLopez.Caching.Benchmarks/CacheEngineBenchmarks.cs`](../benchmarks/EricksonLopez.Caching.Benchmarks/CacheEngineBenchmarks.cs)).

---

## 1. Operation Throughput & Allocation Profile

> **Benchmark Baseline Status:** No `BenchmarkDotNet.Artifacts` baseline reports are currently committed on disk for `dotnet-caching`. Rather than citing unverified nanosecond timings, the table below summarizes the verified allocation and synchronization characteristics from `src/`. Reproduce locally on your target hardware with:
>
> ```bash
> dotnet run --project benchmarks/EricksonLopez.Caching.Benchmarks/EricksonLopez.Caching.Benchmarks.csproj -c Release -- --filter "*"
> ```

| Benchmark Method (`CacheEngineBenchmarks`) | Code Path & Synchronization | Verified Allocation / Runtime Behavior in `src/` |
|---|---|---|
| `MemoryCache_GetAsync_StringHit` | `MemoryCacheProvider.GetAsync<string>` | Lock-free `ConcurrentDictionary` read + `Interlocked` sliding-tick update; returns `Task<Result<string?>>` |
| `MemoryCache_GetOrCreateAsync_IntHit` | `MemoryCacheProvider.GetOrCreateAsync<int>` | Lock-free hit fast-path bypasses per-key `SemaphoreSlim` acquisition |
| `TenantPartitioned_GetAsync_StringHit` | `TenantPartitionedCacheProvider.GetAsync<string>` | Escapes tenant ID segment via `Uri.EscapeDataString` (`tenant:{escapedTenantId}:{key}`) and delegates to inner `ICacheProvider` |
| `MicrosoftHybrid_GetOrCreateAsync_Hit` | `MicrosoftHybridCacheProvider.GetOrCreateAsync` | Wraps `Microsoft.Extensions.Caching.Hybrid.HybridCache` with bounded tracked-key eviction (`16,384` cap) |
| `HybridSerializer_RoundTrip_Aot` | `JsonTypeInfoHybridCacheSerializer<T>` | Source-generated `JsonSerializerContext` over `IBufferWriter<byte>` / `ReadOnlySequence<byte>` (zero reflection) |

---

## 2. Stampede Coalescing Behavior Under Contention

| Scenario | 100 Concurrent Callers | Origin Factory Executions | Stampedes Prevented |
|---|---:|---:|---:|
| Unprotected `IMemoryCache` pattern | 100 cold misses | 100 executions | 0 |
| `MemoryCacheProvider.GetOrCreateAsync` | 100 concurrent callers | **1 execution** | **99** |
| `RedisCacheProvider.GetOrCreateAsync` | 100 distributed callers | **1 execution** (per `SETNX` lease) | **99** |

---

## 3. Architectural Performance Characteristics

- **L1 Fast-Path Reads**: `MemoryCacheProvider.GetAsync` and `GetOrCreateAsync` read directly from `ConcurrentDictionary<string, MemoryCacheEntry>` without acquiring per-key `SemaphoreSlim` locks on cache hits, using atomic `Interlocked` tick updates in `MemoryCacheEntry`.
- **64-Stripe Tag Synchronization**: `MemoryCacheProvider` partitions write and eviction tag-index locking across 64 stripes (`StripeMask = 63`) ordered strictly before per-tag bucket locks.
- **Direct UTF-8 Redis Payloads**: `RedisCacheProvider` invokes `SystemTextJsonCacheSerializer.SerializeToUtf8Bytes` / `DeserializeFromUtf8Bytes` directly, avoiding intermediate UTF-16 string allocations, and uses `IBufferWriter<byte>` / `ReadOnlySequence<byte>` in `RedisDistributedCache` and `JsonTypeInfoHybridCacheSerializer<T>`.
- **Zero-Allocation Telemetry**: `CacheDiagnostics` records OpenTelemetry metrics using stack-allocated `TagList` structs and gates `ActivitySource.StartActivity` behind `ActivitySource.HasListeners()`.
- **Native AOT Serialization Overhead (`EX-AOT-PARTIAL`)**: `HybridSerializer_RoundTrip_Aot` uses `JsonTypeInfoHybridCacheSerializer<T>` backed by a source-generated `JsonSerializerContext` without runtime reflection. Calling `AddMicrosoftHybridCache()` without a `JsonSerializerContext` falls back to upstream reflection-based serialization (`EX-AOT-PARTIAL`), and `SystemTextJsonCacheSerializer.Default` falls back to `JsonSerializerOptions.Default` reflection unless constructed with a `JsonSerializerContext`.
