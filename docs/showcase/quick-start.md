# Quick Start — `EricksonLopez.Caching`

> Synchronized with [`samples/EricksonLopez.Caching.Showcase/Levels/Level01_QuickStart.cs`](../../samples/EricksonLopez.Caching.Showcase/Levels/Level01_QuickStart.cs).

## 1. Installation

```bash
dotnet add package EricksonLopez.Caching
dotnet add package EricksonLopez.Caching.Redis
```

## 2. Basic In-Memory Usage (`Level 01`)

```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

namespace QuickStartDemo;

public static class Program
{
    public static async Task Main()
    {
        using var cache = new MemoryCacheProvider();

        // Store a value
        Result<bool> set = await cache.SetAsync("user:1", "Alice");

        // Retrieve hit
        Result<string?> get = await cache.GetAsync<string>("user:1");

        // Cache miss returns Success(null), never Result.Failure
        Result<string?> miss = await cache.GetAsync<string>("no-key");

        // Single-flight stampede-protected read-through
        Result<string> computed = await cache.GetOrCreateAsync(
            "computed:1",
            async ct =>
            {
                await Task.Delay(1, ct);
                return "Computed";
            },
            CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));

        // Evict key
        Result<bool> removed = await cache.RemoveAsync("user:1");
    }
}
```

## 3. Running the Executable Showcase

```powershell
dotnet run --project samples/EricksonLopez.Caching.Showcase/EricksonLopez.Caching.Showcase.csproj -c Release -- --all
```
