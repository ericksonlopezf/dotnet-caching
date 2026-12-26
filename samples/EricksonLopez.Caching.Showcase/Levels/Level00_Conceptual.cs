// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching.Showcase.Support;
using EricksonLopez.Result;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level00_Conceptual : ILevel
{
    public int LevelNumber => 0;
    public string Title => "Conceptual & Invariant Foundation";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 0 - Conceptual & Invariant Foundation");
        Console.WriteLine("EricksonLopez.Caching: Archetype II multi-tier caching engine for .NET 10 LTS.");
        Console.WriteLine("Core invariants:");
        Console.WriteLine("  1. Single-flight stampede protection (L1 SemaphoreSlim + L2 Redis SETNX lease).");
        Console.WriteLine("  2. Railway-oriented Result<T> control flow (misses return Success(null); faults return Failure(Error)).");
        Console.WriteLine("  3. Fail-closed multi-tenant keyspace isolation (tenant:{escapedId}:{key}).");
        Console.WriteLine("  4. Bounded hybrid L1/L2 TTL coherence without Pub/Sub backplane coupling (ADR-006).");
        Console.WriteLine("  5. Reflection-free Native AOT serialization via source-generated JsonSerializerContext.");

        using var cache = new MemoryCacheProvider();
        var miss = await cache.GetAsync<string>("conceptual:absent");
        ShowcasePrinter.Assert(miss.IsSuccess && miss.Value is null,
            "Contrast vs exception-throwing wrappers: cache miss is Result<T?>.Success(null)");

        var originExecutions = 0;
        var concurrentReads = new Task<Result<string>>[8];
        for (var i = 0; i < concurrentReads.Length; i++)
        {
            concurrentReads[i] = cache.GetOrCreateAsync(
                "conceptual:hot-key",
                async ct =>
                {
                    Interlocked.Increment(ref originExecutions);
                    await Task.Delay(10, ct);
                    return "SingleFlightPayload";
                },
                CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(1)));
        }

        var results = await Task.WhenAll(concurrentReads);
        ShowcasePrinter.Assert(originExecutions == 1 && results[0].IsSuccess,
            "Contrast vs raw IMemoryCache: 8 concurrent misses executed origin factory 1 time");

        ShowcasePrinter.PrintOk("Level 0 complete");
    }
}
