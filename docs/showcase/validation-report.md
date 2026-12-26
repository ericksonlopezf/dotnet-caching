# Showcase Validation Report — `EricksonLopez.Caching`

> Automated verification snapshot for `samples/EricksonLopez.Caching.Showcase` (`Levels 00–11`), `ShowcaseCoverageScanner`, `dotnet test`, and `verify-compliance.ps1`.

---

## Validation Checklist

| Criterion | Status | Evidence |
|---|---|---|
| All examples use only Phase 1 public APIs | PASS | Derived from `docs/showcase/api-inventory.md` |
| Clean Release build (`-warnaserror`) | PASS | `0 Warning(s)`, `0 Error(s)` |
| Autonomous non-interactive E2E (`--all`) | PASS | `Levels 00–11` complete with exit code `0` and `Console.IsInputRedirected` guard |
| `ShowcaseCoverageScanner --min-coverage 100` | PASS | `51 / 51` public methods covered (`100.00%`, `0` uncovered) |
| Semantic overload, options & AOT verification | PASS | Covers `MemoryCacheOptions.DefaultAbsoluteExpiration`, `RedisCacheOptions.JsonSerializerContext`, `HybridCacheProvider` 2/3/4-arg ctors, `MicrosoftHybridCacheProvider` 2/4-arg ctors, `RedisDistributedCache` all 12 methods, `TenantPartitionedCacheProvider.ClearCurrentTenantAsync`, `ReapplyTenantPartitionIfConfigured`, `SystemTextJsonCacheSerializer(JsonSerializerContext)`, `JsonTypeInfoHybridCacheSerializer<T>`, `SystemTextJsonHybridCacheSerializerFactory`, and `CacheDiagnostics.IncludeSensitiveKeyTags` |
| Mermaid 12 compliance (`FEAT025`) | PASS | Zero `<br/>` / HTML tags inside Mermaid nodes; quoted labels across `docs/architecture.md`, `docs/showcase/functional-map.md`, `docs/readme.md` |
| Cookbook (7 sections/recipe) & API Ref (12 sections/member) | PASS | Verified in `docs/cookbook.md` and `docs/api-reference.md` |
| Zero-tolerance repository compliance | PASS | `scripts/verify-compliance.ps1` exits `0` (`0` violations) |
