// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Caching.Showcase.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level06_ErrorHandling : ILevel
{
    public int LevelNumber => 6;
    public string Title => "Fault Models, Error Handling & Recovery";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 6 - Fault Models & Error Handling");
        using var cache = new MemoryCacheProvider();

        // Factory failure without fail-safe
        var fail = await cache.GetOrCreateAsync<string>("fail:key",
            factory: ct => throw new InvalidOperationException("DB timeout"),
            options: CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        ShowcasePrinter.Assert(fail.IsFailure, "Factory failure -> Result.Failure");
        ShowcasePrinter.Assert(fail.Error.Code == "Cache.Memory.FactoryFailed", $"Error code: {fail.Error.Code}");

        // ArgumentNullException guards
        try { await cache.GetAsync<string>(null!); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "GetAsync null key"); }
        try { await cache.SetAsync<string>(null!, "v"); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "SetAsync null key"); }
        try { await cache.RemoveAsync(null!); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "RemoveAsync null key"); }
        try { await cache.GetOrCreateAsync<string>(null!, ct => Task.FromResult("")); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "GetOrCreate null key"); }
        try { await cache.GetOrCreateAsync<string>("k", null!); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "GetOrCreate null factory"); }

        // RemoveByPrefixAsync empty/whitespace
        try { await cache.RemoveByPrefixAsync(""); } catch (ArgumentException) { ShowcasePrinter.Assert(true, "RemoveByPrefix empty guard"); }
        try { await cache.RemoveByPrefixAsync("   "); } catch (ArgumentException) { ShowcasePrinter.Assert(true, "RemoveByPrefix whitespace guard"); }

        // ExpireAsync non-positive TTL
        await cache.SetAsync("eg", "G");
        var be = await cache.ExpireAsync("eg", TimeSpan.Zero);
        ShowcasePrinter.Assert(be.IsFailure && be.Error.Code == "Cache.InvalidTimeToLive", "ExpireAsync zero TTL guard");
        var ne = await cache.ExpireAsync("eg", TimeSpan.FromSeconds(-1));
        ShowcasePrinter.Assert(ne.IsFailure, "ExpireAsync negative TTL guard");

        // ICacheInvalidator error codes
        var inv = new CacheInvalidator(cache);
        var ek = await inv.InvalidateAsync("");
        ShowcasePrinter.Assert(ek.IsFailure && ek.Error.Code == "Cache.InvalidKey", "InvalidateAsync empty key code");
        var ep = await inv.InvalidateByPrefixAsync("  ");
        ShowcasePrinter.Assert(ep.IsFailure && ep.Error.Code == "Cache.InvalidPrefix", "InvalidateByPrefix empty code");
        var et = await inv.InvalidateByTagAsync("");
        ShowcasePrinter.Assert(et.IsFailure && et.Error.Code == "Cache.InvalidTag", "InvalidateByTag empty code");

        // Tag invalidation on non-ITaggedCacheProvider
        var ntInv = new CacheInvalidator(new NonTaggedCacheProvider());
        var nt = await ntInv.InvalidateByTagAsync("some-tag");
        ShowcasePrinter.Assert(nt.IsFailure && nt.Error.Code == "Cache.TagsNotSupported", "TagsNotSupported code");

        // Cache miss is always Success(null)
        var miss = await cache.GetAsync<string>("no-key");
        ShowcasePrinter.Assert(miss.IsSuccess && miss.Value == null && !miss.IsFailure, "Cache miss = Success(null)");

        // RedisCacheProvider reserved key guards & FailOpen vs fail-closed ConnectionFailed
        var mux = new FakeConnectionMultiplexer { ThrowTimeoutOnGetDatabase = true };
        using var strictRedis = new RedisCacheProvider(
            mux,
            Options.Create(new RedisCacheOptions { MaxRetries = 0, FailOpen = false }),
            NullLogger<RedisCacheProvider>.Instance,
            new SystemTextJsonCacheSerializer(ShowcaseCacheJsonContext.Default),
            TimeProvider.System);

        try { await strictRedis.GetAsync<string>("tag:orders"); }
        catch (ArgumentException) { ShowcasePrinter.Assert(true, "RedisCacheProvider rejects reserved 'tag:' prefix"); }
        try { await strictRedis.SetAsync("orders:__lock", "bad"); }
        catch (ArgumentException) { ShowcasePrinter.Assert(true, "RedisCacheProvider rejects ':__lock' suffix"); }
        try { await strictRedis.ExistsAsync("orders:__tags"); }
        catch (ArgumentException) { ShowcasePrinter.Assert(true, "RedisCacheProvider rejects ':__tags' suffix"); }
        try { await strictRedis.RefreshAsync("orders:__sliding"); }
        catch (ArgumentException) { ShowcasePrinter.Assert(true, "RedisCacheProvider rejects ':__sliding' suffix"); }

        var connFail = await strictRedis.GetAsync<string>("orders:42");
        ShowcasePrinter.Assert(connFail.IsFailure && connFail.Error.Code == "Cache.Redis.ConnectionFailed",
            "RedisCacheProvider FailOpen=false returns Cache.Redis.ConnectionFailed");

        await using var failOpenRedis = new RedisCacheProvider(
            mux,
            Options.Create(new RedisCacheOptions { MaxRetries = 0, FailOpen = true }),
            NullLogger<RedisCacheProvider>.Instance);
        var degradedRead = await failOpenRedis.GetAsync<string>("orders:42");
        ShowcasePrinter.Assert(degradedRead.IsSuccess && degradedRead.Value is null,
            "RedisCacheProvider FailOpen=true degrades read timeout to Success(null)");

        // HybridCacheProvider fail-closed removal when L2 fails
        using var l1 = new MemoryCacheProvider();
        var strictHybrid = new HybridCacheProvider(l1, strictRedis, failOpenOnRemoval: false);
        var strictRem = await strictHybrid.RemoveAsync("orders:42");
        ShowcasePrinter.Assert(strictRem.IsFailure, "HybridCacheProvider failOpenOnRemoval=false propagates L2 removal failure");

        // Post-disposal ObjectDisposedException guard
        strictRedis.Dispose();
        try { await strictRedis.GetAsync<string>("orders:42"); }
        catch (ObjectDisposedException) { ShowcasePrinter.Assert(true, "RedisCacheProvider throws ObjectDisposedException after Dispose"); }

        ShowcasePrinter.PrintOk("Level 6 complete");
    }
}
