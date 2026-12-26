// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Showcase.Support;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level01_QuickStart : ILevel
{
    public int LevelNumber => 1;
    public string Title => "Quick Start";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 1 - Quick Start");
        using var cache = new MemoryCacheProvider();

        var set = await cache.SetAsync("user:1", "Alice");
        ShowcasePrinter.Assert(set.IsSuccess && set.Value, "SetAsync");

        var get = await cache.GetAsync<string>("user:1");
        ShowcasePrinter.Assert(get.IsSuccess && get.Value == "Alice", "GetAsync hit");

        var miss = await cache.GetAsync<string>("no-key");
        ShowcasePrinter.Assert(miss.IsSuccess && miss.Value == null, "GetAsync miss = Success(null)");

        var goc = await cache.GetOrCreateAsync<string>("computed:1",
            async ct => { await Task.Delay(1, ct); return "Computed"; });
        ShowcasePrinter.Assert(goc.IsSuccess && goc.Value == "Computed", "GetOrCreateAsync");

        var rem = await cache.RemoveAsync("user:1");
        ShowcasePrinter.Assert(rem.IsSuccess && rem.Value, "RemoveAsync existing");

        var remMiss = await cache.RemoveAsync("no-key");
        ShowcasePrinter.Assert(remMiss.IsSuccess && !remMiss.Value, "RemoveAsync nonexistent = false");

        ShowcasePrinter.PrintOk("Level 1 complete");
    }
}
