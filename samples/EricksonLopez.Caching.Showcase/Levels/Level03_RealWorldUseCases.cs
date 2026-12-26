// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Showcase.Support;
using EricksonLopez.Result;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level03_RealWorldUseCases : ILevel
{
    private static readonly string[] PrefixList = ["svc:orders:", "svc:catalog:"];
    private static readonly string[] TagsBulk = ["grp-a", "grp-b"];

    public int LevelNumber => 3;
    public string Title => "Real World Use Cases & Stampede Protection";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 3 - Real Use Cases");
        using var cache = new MemoryCacheProvider();

        // Single-flight stampede protection
        var callCount = 0;
        var tasks = new Task<Result<string>>[20];
        for (var i = 0; i < 20; i++)
        {
            tasks[i] = cache.GetOrCreateAsync<string>("catalog:featured", async ct =>
            {
                Interlocked.Increment(ref callCount);
                await Task.Delay(20, ct);
                return "FeaturedProducts";
            }, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        }
        await Task.WhenAll(tasks);
        ShowcasePrinter.Assert(callCount == 1, $"Single-flight: factory called {callCount}x (expected 1)");

        // GetOrCreateAsync with sliding + full options
        await cache.GetOrCreateAsync<int>("stats", ct => Task.FromResult(42), CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(30)));
        var fullOpts = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
            FailSafeMaxStale = TimeSpan.FromHours(1),
            Tags = new[] { "catalog" }
        };
        await cache.GetOrCreateAsync<string>("catalog:summary", ct => Task.FromResult("Summary"), fullOpts);

        // CacheInvalidator - all 6 methods
        var inv = new CacheInvalidator(cache);

        await cache.SetAsync("inv:1", "V1");
        ShowcasePrinter.Assert((await inv.InvalidateAsync("inv:1")).IsSuccess, "InvalidateAsync");

        await cache.SetAsync("inv:m:1", "V1");
        await cache.SetAsync("inv:m:2", "V2");
        var invMany = await inv.InvalidateManyAsync(new[] { "inv:m:1", "inv:m:2" });
        ShowcasePrinter.Assert(invMany.IsSuccess && invMany.Value == 2, "InvalidateManyAsync");

        await cache.SetAsync("orders:1", "O1");
        await cache.SetAsync("orders:2", "O2");
        ShowcasePrinter.Assert((await inv.InvalidateByPrefixAsync("orders:")).IsSuccess, "InvalidateByPrefixAsync");

        await cache.SetAsync("svc:orders:1", "O");
        await cache.SetAsync("svc:catalog:1", "C");
        ShowcasePrinter.Assert((await inv.InvalidateByPrefixesAsync(PrefixList)).IsSuccess, "InvalidateByPrefixesAsync");

        await cache.SetAsync("t1", "T", new CacheEntryOptions { Tags = new[] { "grp-a" } });
        ShowcasePrinter.Assert((await inv.InvalidateByTagAsync("grp-a")).IsSuccess, "InvalidateByTagAsync");

        await cache.SetAsync("t2", "T2", new CacheEntryOptions { Tags = new[] { "grp-a" } });
        await cache.SetAsync("t3", "T3", new CacheEntryOptions { Tags = new[] { "grp-b" } });
        ShowcasePrinter.Assert((await inv.InvalidateByTagsAsync(TagsBulk)).IsSuccess, "InvalidateByTagsAsync");

        ShowcasePrinter.PrintOk("Level 3 complete");
    }
}
