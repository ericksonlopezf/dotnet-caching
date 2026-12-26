// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Showcase.Support;
using Microsoft.Extensions.DependencyInjection;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level04_AdvancedIntegration : ILevel
{
    private static readonly string[] TenantKeys = ["profile", "settings"];
    private static readonly string[] HybridKeys = ["hybrid:product:1", "hybrid:product:2"];

    public int LevelNumber => 4;
    public string Title => "Advanced Integration (Hybrid, MicrosoftHybrid & Multi-Tenant)";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 4 - Advanced Integration");

        // HybridCacheProvider - 2, 3, and 4-argument constructors + DefaultLocalPromotionDuration
        using var l1 = new MemoryCacheProvider();
        using var l2 = new MemoryCacheProvider();
        var hybrid = new HybridCacheProvider(l1, l2, failOpenOnRemoval: true);
        using var l1s = new MemoryCacheProvider();
        using var l2s = new MemoryCacheProvider();
        var hybridStrict = new HybridCacheProvider(
            l1s,
            l2s,
            failOpenOnRemoval: false,
            defaultLocalPromotionDuration: TimeSpan.FromSeconds(15));
        ShowcasePrinter.Assert(
            HybridCacheProvider.DefaultLocalPromotionDuration == TimeSpan.FromSeconds(30),
            "HybridCacheProvider.DefaultLocalPromotionDuration == 30s");

        // L2-to-L1 bounded promotion on hybridStrict
        await l2s.SetAsync("promo:1", "FromL2", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));
        var promoted = await hybridStrict.GetAsync<string>("promo:1");
        ShowcasePrinter.Assert(promoted.IsSuccess && promoted.Value == "FromL2", "HybridCacheProvider L2->L1 bounded promotion");
        ShowcasePrinter.Assert((await l1s.ExistsAsync("promo:1")).Value, "Promoted entry populated in L1");

        ShowcasePrinter.Assert((await hybrid.SetAsync("p:1", "Laptop", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)))).Value, "Hybrid SetAsync");
        ShowcasePrinter.Assert((await hybrid.GetAsync<string>("p:1")).Value == "Laptop", "Hybrid GetAsync");
        ShowcasePrinter.Assert((await hybrid.ExistsAsync("p:1")).Value, "Hybrid ExistsAsync");

        // GetOrCreateAsync with HybridCacheEntryOptions (distinct L1/L2 TTLs)
        var tierOpts = HybridCacheEntryOptions.FromDurations(TimeSpan.FromMinutes(1), TimeSpan.FromHours(4));
        ShowcasePrinter.Assert((await hybrid.GetOrCreateAsync<string>("p:2", async ct => { await Task.Delay(1, ct); return "Monitor"; }, tierOpts)).Value == "Monitor", "Hybrid GetOrCreate HybridOpts");

        // GetOrCreateAsync with HybridCacheEntryOptions including fail-safe + tags
        var hf = new HybridCacheEntryOptions
        {
            LocalCacheDuration = TimeSpan.FromMinutes(2),
            DistributedCacheDuration = TimeSpan.FromHours(8),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(8),
            FailSafeMaxStale = TimeSpan.FromHours(2),
            Tags = new[] { "products" }
        };
        ShowcasePrinter.Assert((await hybrid.GetOrCreateAsync<string>("p:3", ct => Task.FromResult("TV"), hf)).Value == "TV", "Hybrid GetOrCreate full HybridOpts");

        await hybrid.SetAsync("hybrid:product:1", "P1");
        await hybrid.SetAsync("hybrid:product:2", "P2");
        ShowcasePrinter.Assert((await hybrid.GetManyAsync<string>(HybridKeys)).Value.Count == 2, "Hybrid GetManyAsync");

        var hbatch = new Dictionary<string, string> { ["hyb:a"] = "A", ["hyb:b"] = "B" };
        ShowcasePrinter.Assert((await hybrid.SetManyAsync(hbatch, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)))).Value, "Hybrid SetManyAsync");

        ITaggedCacheProvider th = hybrid;
        ShowcasePrinter.Assert((await th.SetWithTagsAsync("hyb:t:1", "T1", new[] { "htag" }, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)))).Value, "Hybrid SetWithTagsAsync");
        ShowcasePrinter.Assert((await th.RemoveByTagAsync("htag")).IsSuccess, "Hybrid RemoveByTagAsync");
        ShowcasePrinter.Assert((await th.RemoveByTagsAsync(new[] { "htag-x" })).IsSuccess, "Hybrid RemoveByTagsAsync");

        await hybrid.SetAsync("hyb:cat:1", "C1");
        ShowcasePrinter.Assert((await hybrid.RemoveByPrefixAsync("hyb:cat:")).Value, "Hybrid RemoveByPrefixAsync");

        await hybrid.SetAsync("hyb:m:1", "M1");
        await hybrid.SetAsync("hyb:m:2", "M2");
        ShowcasePrinter.Assert((await hybrid.RemoveManyAsync(new[] { "hyb:m:1", "hyb:m:2" })).IsSuccess, "Hybrid RemoveManyAsync");

        ShowcasePrinter.Assert((await hybrid.RemoveAsync("p:1")).Value, "Hybrid RemoveAsync");

        await hybrid.SetAsync("exp:h:1", "E", CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1)));
        ShowcasePrinter.Assert((await hybrid.ExpireAsync("exp:h:1", TimeSpan.FromMinutes(15))).IsSuccess, "Hybrid ExpireAsync");

        await hybrid.SetAsync("ref:h:1", "R", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(10)));
        ShowcasePrinter.Assert((await hybrid.RefreshAsync("ref:h:1")).IsSuccess, "Hybrid RefreshAsync");

        // MicrosoftHybridCacheProvider via DI + Native AOT JsonSerializerContext
        {
            var services = new ServiceCollection();
            services.AddMicrosoftHybridCache(
                configure: opt => opt.DefaultEntryOptions = new Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions
                {
                    Expiration = TimeSpan.FromMinutes(10),
                    LocalCacheExpiration = TimeSpan.FromMinutes(1)
                },
                jsonSerializerContext: ShowcaseCacheJsonContext.Default);
            using var sp = services.BuildServiceProvider();
            var msHybrid = sp.GetRequiredService<MicrosoftHybridCacheProvider>();

            var item = new ProductDto(77, "AOT Headset", 89.50m);
            ShowcasePrinter.Assert((await msHybrid.SetAsync("ms:prod:77", item, HybridCacheEntryOptions.FromDurations(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10)))).Value,
                "MicrosoftHybridCacheProvider SetAsync<ProductDto>");
            ShowcasePrinter.Assert((await msHybrid.ExistsAsync("ms:prod:77")).Value,
                "MicrosoftHybridCacheProvider ExistsAsync");
            var loaded = await msHybrid.GetAsync<ProductDto>("ms:prod:77");
            ShowcasePrinter.Assert(loaded.IsSuccess && loaded.Value?.Name == "AOT Headset",
                "MicrosoftHybridCacheProvider GetAsync<ProductDto>");

            var computed = await msHybrid.GetOrCreateAsync(
                "ms:prod:78",
                static _ => Task.FromResult(new ProductDto(78, "AOT Dock", 129.00m)),
                CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
            ShowcasePrinter.Assert(computed.IsSuccess && computed.Value.Id == 78,
                "MicrosoftHybridCacheProvider GetOrCreateAsync<ProductDto>");

            await msHybrid.SetWithTagsAsync("ms:tag:1", "Tagged", ["ms-group"]);
            ShowcasePrinter.Assert((await msHybrid.RemoveByTagAsync("ms-group")).Value,
                "MicrosoftHybridCacheProvider RemoveByTagAsync");
            await msHybrid.SetWithTagsAsync("ms:tag:2", "Tagged2", ["ms-g1", "ms-g2"]);
            ShowcasePrinter.Assert((await msHybrid.RemoveByTagsAsync(["ms-g1", "ms-g2"])).Value,
                "MicrosoftHybridCacheProvider RemoveByTagsAsync");
            await msHybrid.SetAsync("ms:pref:1", "P1");
            ShowcasePrinter.Assert((await msHybrid.RemoveByPrefixAsync("ms:pref:")).Value,
                "MicrosoftHybridCacheProvider RemoveByPrefixAsync");
            ShowcasePrinter.Assert((await msHybrid.RemoveManyAsync(["ms:prod:77", "ms:prod:78"])).Value == 2,
                "MicrosoftHybridCacheProvider RemoveManyAsync");
            ShowcasePrinter.Assert((await msHybrid.RemoveAsync("ms:tag:2")).Value,
                "MicrosoftHybridCacheProvider RemoveAsync");
        }

        // TenantPartitionedCacheProvider - all methods + ClearCurrentTenantAsync + fail-closed guard
        using var inner = new MemoryCacheProvider();
        string? currentTenant = "tenant:alpha";
        var tc = new TenantPartitionedCacheProvider(inner, () => currentTenant);
        ITaggedCacheProvider tt = tc;

        await tc.SetAsync("config", "AlphaValue", CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));
        ShowcasePrinter.Assert((await tc.GetAsync<string>("config")).Value == "AlphaValue", "Tenant GetAsync (URI-escaped colon tenant)");
        ShowcasePrinter.Assert((await inner.ExistsAsync("tenant:tenant%3Aalpha:config")).Value, "Tenant URI-escaped key segment verified");
        ShowcasePrinter.Assert((await tc.ExistsAsync("config")).Value, "Tenant ExistsAsync");
        ShowcasePrinter.Assert((await tc.GetManyAsync<string>(TenantKeys)).IsSuccess, "Tenant GetManyAsync");
        ShowcasePrinter.Assert((await tc.RefreshAsync("config")).Value, "Tenant RefreshAsync");
        ShowcasePrinter.Assert((await tc.ExpireAsync("config", TimeSpan.FromMinutes(5))).Value, "Tenant ExpireAsync");

        var tbatch = new Dictionary<string, string> { ["settings"] = "{}" };
        ShowcasePrinter.Assert((await tc.SetManyAsync(tbatch, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)))).IsSuccess, "Tenant SetManyAsync");
        ShowcasePrinter.Assert((await tc.RemoveManyAsync(TenantKeys)).IsSuccess, "Tenant RemoveManyAsync");

        await tc.SetAsync("pref:x", "X");
        ShowcasePrinter.Assert((await tc.RemoveByPrefixAsync("pref:")).Value, "Tenant RemoveByPrefixAsync");

        await tt.SetWithTagsAsync("tag:1", "TV", new[] { "t-tag" }, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        ShowcasePrinter.Assert((await tt.RemoveByTagAsync("t-tag")).IsSuccess, "Tenant RemoveByTagAsync");
        ShowcasePrinter.Assert((await tt.RemoveByTagsAsync(new[] { "t-tag-2" })).IsSuccess, "Tenant RemoveByTagsAsync");

        ShowcasePrinter.Assert((await tc.GetOrCreateAsync<string>("lazy:1", async ct => { await Task.Delay(1, ct); return "TenantLazy"; })).Value == "TenantLazy", "Tenant GetOrCreateAsync");

        await tc.SetAsync("del:1", "D");
        ShowcasePrinter.Assert((await tc.RemoveAsync("del:1")).Value, "Tenant RemoveAsync");

        // Tenant isolation + ClearCurrentTenantAsync
        currentTenant = "tenant-beta";
        await tc.SetAsync("isolation:key", "BetaOnly");
        ShowcasePrinter.Assert((await tc.GetAsync<string>("isolation:key")).Value == "BetaOnly", "Tenant isolation: beta can read its own key");

        currentTenant = "tenant:alpha";
        await tc.SetAsync("purge:me", "GoneSoon");
        ShowcasePrinter.Assert((await tc.GetAsync<string>("isolation:key")).Value is null, "Tenant isolation: alpha cannot see beta's key");
        ShowcasePrinter.Assert((await tc.ClearCurrentTenantAsync()).Value, "TenantPartitionedCacheProvider.ClearCurrentTenantAsync");
        ShowcasePrinter.Assert((await tc.GetAsync<string>("purge:me")).Value is null, "ClearCurrentTenantAsync evicted active tenant keys");

        currentTenant = "tenant-beta";
        ShowcasePrinter.Assert((await tc.GetAsync<string>("isolation:key")).Value == "BetaOnly",
            "ClearCurrentTenantAsync preserved tenant-beta entries");

        // Fail-closed guard on null/whitespace tenant context
        currentTenant = null;
        try
        {
            await tc.GetAsync<string>("config");
            ShowcasePrinter.Assert(false, "Expected fail-closed InvalidOperationException");
        }
        catch (InvalidOperationException)
        {
            ShowcasePrinter.Assert(true, "TenantPartitionedCacheProvider fails closed on null tenant");
        }

        ShowcasePrinter.PrintOk("Level 4 complete");
    }
}
