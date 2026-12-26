# Troubleshooting & Migration Guide — `EricksonLopez.Caching`

## Common Issues & Resolutions

| Issue | Root Cause | Resolution |
|---|---|---|
| `Result<T>` returns failure on Redis operation | Redis connection unavailable, timeout exceeded, or corrupt payload | Inspect `result.Error.Code` (`Cache.Redis.ConnectionFailed`, `Cache.Redis.DeserializationFailed`), set `RedisCacheOptions.FailOpen = true` for read degradation, or use `HybridCacheProvider`. |
| `GetAsync<T>` returns `IsSuccess == true` with `Value == null` | Cache miss is a normal state, not an error | Check `result.IsSuccess && result.Value is not null` (or `ExistsAsync` when `null` is a cached sentinel). |
| Serialization failure in Native AOT | Using `SystemTextJsonCacheSerializer.Default` without `JsonSerializerContext` | Pass a source-generated `JsonSerializerContext` to `SystemTextJsonCacheSerializer(context)`, `RedisCacheOptions.JsonSerializerContext`, or `AddMicrosoftHybridCache(..., jsonSerializerContext: ...)`. |
| `InvalidOperationException` in `TenantPartitionedCacheProvider` | `tenantIdResolver` returned `null`, `""`, or whitespace (`BC-015`) | Supply an explicit tenant ID (e.g., `"system"` for background jobs) or inject the non-partitioned inner `ICacheProvider` for global keys. |
| `ArgumentException` on `RemoveByPrefixAsync` / `RemoveByTagAsync` / `RedisCacheProvider` | Blank prefix/tag (`BC-001`) or reserved key affix (`tag:`, `:__lock`, `:__tags`, `:__sliding`) (`BC-012`) | Supply a non-whitespace prefix/tag and avoid reserved Redis metadata affixes in user keys. |
| `HybridCacheProvider.RemoveAsync` fails on L2 outage | `failOpenOnRemoval` defaults to `false` (`BC-016`) | Handle `result.IsFailure` for strict invalidation consistency, or opt into `new HybridCacheProvider(l1, l2, failOpenOnRemoval: true)` where best-effort removal is acceptable. |

---

## Quick Migration Checklist (From BCL Primitives)

1. Replace exception-throwing cache wrappers with `ICacheProvider` returning `Result<T>`.
2. Replace manual double-checked locking around `IMemoryCache` / `IDistributedCache` with `ICacheProvider.GetOrCreateAsync`, which provides built-in single-flight stampede protection.
3. For multi-tier caching (L1 in-memory + L2 Redis), register `HybridCacheProvider` via `AddHybridCache(...)` or adopt `MicrosoftHybridCacheProvider` via `AddRedisDistributedCache(...)` + `AddMicrosoftHybridCache(...)` (see [`docs/migration-v2.md`](migration-v2.md)).
