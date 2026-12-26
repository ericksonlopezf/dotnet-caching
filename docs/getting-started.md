# Getting Started — `EricksonLopez.Caching`

## 1. Installation

```bash
dotnet add package EricksonLopez.Caching
dotnet add package EricksonLopez.Caching.Redis
```

## 2. Registering In-Memory or Multi-Tier Caching

```csharp
using System;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

// Register L1 MemoryCacheProvider with bounded capacity and default TTL
services.AddMemoryCacheProvider(options =>
{
    options.MaxCapacity = 50_000;
    options.DefaultAbsoluteExpiration = TimeSpan.FromMinutes(5);
    options.CompactPercentage = 0.25;
});
services.AddCacheInvalidator();
```

## 3. Using `ICacheProvider` With `Result<T>`

```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;

using var serviceProvider = services.BuildServiceProvider();
var cache = serviceProvider.GetRequiredService<ICacheProvider>();

var setResult = await cache.SetAsync(
    "product:42",
    "Mechanical Keyboard",
    CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));

if (setResult.IsSuccess)
{
    Result<string?> getResult = await cache.GetAsync<string>("product:42");
    Console.WriteLine($"Value: {getResult.Value}");
}

// Stampede-protected GetOrCreateAsync
Result<string> computed = await cache.GetOrCreateAsync(
    "product:summary",
    async ct =>
    {
        await Task.Delay(5, ct);
        return "Summary Payload";
    },
    CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
```

## 4. Tag-Based Invalidation (`ITaggedCacheProvider`)

```csharp
using System;
using EricksonLopez.Caching;

using var taggedCache = new MemoryCacheProvider();
await taggedCache.SetWithTagsAsync(
    "item:1",
    "Laptop",
    ["electronics", "featured"],
    CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(15)));

await taggedCache.RemoveByTagAsync("electronics");
```
