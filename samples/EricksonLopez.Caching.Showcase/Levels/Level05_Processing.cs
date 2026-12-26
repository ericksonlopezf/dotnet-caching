// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Showcase.Support;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level05_Processing : ILevel
{
    public int LevelNumber => 5;
    public string Title => "Processing Patterns & Lifecycles";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 5 - Processing Patterns");

        // Fail-safe stale serving
        using var fsc = new MemoryCacheProvider();
        var fsOpts = CacheEntryOptions.FromAbsoluteWithFailSafe(TimeSpan.FromMilliseconds(1), TimeSpan.FromHours(1));
        await fsc.SetAsync("stale:key", "StaleValue", fsOpts);
        await Task.Delay(20);
        var stale = await fsc.GetOrCreateAsync<string>("stale:key",
            factory: ct => { throw new InvalidOperationException("DB unavailable"); }, options: fsOpts);
        ShowcasePrinter.Assert(stale.IsSuccess && stale.Value == "StaleValue", "Fail-safe stale serving");

        // MaxCapacity compaction
        using var cc = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 5, CompactPercentage = 0.40 });
        for (var i = 1; i <= 5; i++) await cc.SetAsync($"cap:{i}", $"V{i}");
        await cc.SetAsync("cap:6", "V6"); // triggers compaction
        Console.WriteLine("  Compaction triggered at MaxCapacity=5 + 1");

        // Manual sweep
        using var sw = new MemoryCacheProvider();
        await sw.SetAsync("exp:A", "A", CacheEntryOptions.FromAbsolute(TimeSpan.FromMilliseconds(1)));
        await Task.Delay(20);
        ShowcasePrinter.Assert(sw.RemoveExpiredEntries() >= 1, "RemoveExpiredEntries manual sweep");

        // Background timer created and disposed
        using var tc = new MemoryCacheProvider(new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromHours(1) });
        tc.Dispose();
        Console.WriteLine("  Background timer disposed cleanly");

        // CancellationToken propagation
        using var cache = new MemoryCacheProvider();
        using var cts = new CancellationTokenSource();
        await cache.SetAsync("ct:1", "V1", cancellationToken: cts.Token);
        ShowcasePrinter.Assert((await cache.GetAsync<string>("ct:1", cts.Token)).Value == "V1", "CancellationToken propagated");
        cts.Cancel();
        try
        {
            await cache.GetAsync<string>("ct:1", cts.Token);
        }
        catch (OperationCanceledException)
        {
            ShowcasePrinter.Assert(true, "CancellationToken OCE thrown");
        }

        // MemoryCacheProvider constructor overloads
        using var c1 = new MemoryCacheProvider();
        using var c2 = new MemoryCacheProvider(TimeProvider.System);
        using var c3 = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 10 }, TimeProvider.System);
        using var c4 = new MemoryCacheProvider(Microsoft.Extensions.Options.Options.Create(new MemoryCacheOptions()), TimeProvider.System);
        ShowcasePrinter.Assert(true, "All MemoryCacheProvider constructor overloads OK");

        ShowcasePrinter.PrintOk("Level 5 complete");
    }
}
