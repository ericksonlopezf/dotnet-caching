# Quickstart — `EricksonLopez.Caching`

Get started with **EricksonLopez.Caching** on `.NET 10 LTS` (`net10.0`). Build single-tier or multi-tier cache topologies (L1 Memory + L2 Redis) with automatic single-flight stampede shields, fail-closed multi-tenancy, and tag-based invalidations.

---

## 1. Installation

Install the core caching library and the optional Redis L2 distributed provider:

```bash
dotnet add package EricksonLopez.Caching
dotnet add package EricksonLopez.Caching.Redis
```

---

## 2. Register Hybrid Cache in Dependency Injection

In `Program.cs`:

```csharp
using System;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

services.AddMemoryCacheProvider(options =>
{
    options.MaxCapacity = 50_000;
    options.DefaultAbsoluteExpiration = TimeSpan.FromMinutes(5);
});

services.AddRedisCaching(options =>
{
    options.Configuration = "localhost:6379,abortConnect=false";
    options.InstanceName = "catalog";
    options.LockTimeout = TimeSpan.FromSeconds(10);
});

services.AddHybridCache(
    localCacheFactory: sp => sp.GetRequiredService<MemoryCacheProvider>(),
    distributedCacheFactory: sp => sp.GetRequiredService<RedisCacheProvider>());

services.AddCacheInvalidator();
```

---

## 3. Atomic `GetOrCreateAsync` with Stampede Coalescing

Use `ICacheProvider` to atomically fetch or populate cached data with `Result<T>` flow control:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace QuickstartSample;

public sealed record ProductDto(Guid Id, string Name, decimal Price);

public interface IProductRepository
{
    Guid VendorId { get; }
    Task<ProductDto> FindByIdAsync(Guid id, CancellationToken ct);
}

public sealed class ProductCatalogService(ICacheProvider cache, IProductRepository repo)
{
    public async Task<Result<ProductDto>> GetProductAsync(Guid id, CancellationToken ct)
    {
        var options = new HybridCacheEntryOptions
        {
            LocalCacheDuration = TimeSpan.FromSeconds(30),
            DistributedCacheDuration = TimeSpan.FromHours(1),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1),
            Tags = ["catalog", $"vendor:{repo.VendorId}"]
        };

        return await cache.GetOrCreateAsync(
            key: $"products:{id:N}",
            factory: token => repo.FindByIdAsync(id, token),
            options: options,
            cancellationToken: ct);
    }
}
```

---

## 4. Multi-Key Tag Eviction

Inject `ICacheInvalidator` into command handlers to invalidate entire clusters of cached entries by tag in a single call:

```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace QuickstartSample;

public sealed class ProductAdminService(ICacheInvalidator invalidator)
{
    public async Task<Result<bool>> UpdateCatalogAsync(CancellationToken ct)
    {
        // Evicts all entries associated with the 'catalog' tag across L1 and L2
        return await invalidator.InvalidateByTagAsync("catalog", ct);
    }
}
```
