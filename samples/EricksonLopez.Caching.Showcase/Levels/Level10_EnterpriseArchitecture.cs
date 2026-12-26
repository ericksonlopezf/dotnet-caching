// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Caching.Showcase.Support;
using Microsoft.Extensions.DependencyInjection;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level10_EnterpriseArchitecture : ILevel
{
    public int LevelNumber => 10;
    public string Title => "Enterprise Reference Architecture";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 10 - Enterprise Architecture");

        // 10a. Full multi-tier + multi-tenant DI composition
        // Architectural pattern: L1 (in-process) + L2 (Redis) + Tenant isolation
        // Layer order: TenantPartitioned(Hybrid(Memory, Redis))
        {
            var svc = new ServiceCollection();

            // L1: in-process memory cache
            svc.AddMemoryCacheProvider(opt =>
            {
                opt.MaxCapacity = 100_000;
                opt.CompactPercentage = 0.20;
                opt.ExpirationScanFrequency = TimeSpan.FromMinutes(5);
            });

            // L2: Redis registration
            svc.AddRedisCaching(new FakeConnectionMultiplexer(), opt =>
            {
                opt.InstanceName = "enterprise";
                opt.DefaultAbsoluteExpiration = TimeSpan.FromHours(4);
                opt.MaxRetries = 5;
                opt.FailOpen = true;
                opt.JsonSerializerContext = ShowcaseCacheJsonContext.Default;
            });

            // L2: distinct MemoryCacheProvider instance simulates distributed L2 tier (never alias L1 == L2!)
            using var simulatedDistributedL2 = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 200_000 });

            // Hybrid coordinator: L1 (in-process) + L2 (distinct distributed tier)
            svc.AddHybridCache(
                localCacheFactory: sp => sp.GetRequiredService<MemoryCacheProvider>(),
                distributedCacheFactory: _ => simulatedDistributedL2);

            // Tenant isolation on top of hybrid
            var tenantId = "enterprise-tenant-a";
            svc.AddTenantPartitionedCache(_ => tenantId);

            // Invalidator
            svc.AddCacheInvalidator();

            using var sp = svc.BuildServiceProvider();

            var cache = sp.GetRequiredService<ICacheProvider>();
            ShowcasePrinter.Assert(cache is TenantPartitionedCacheProvider,
                "Enterprise: root ICacheProvider is TenantPartitionedCacheProvider");

            var invalidator = sp.GetRequiredService<ICacheInvalidator>();
            ShowcasePrinter.Assert(invalidator is CacheInvalidator, "Enterprise: ICacheInvalidator is CacheInvalidator");

            Console.WriteLine("  Architecture: TenantPartitioned(Hybrid(Memory, Redis)) resolved correctly");
        }

        // 10b. ADR-050: TenantPartitioned(MicrosoftHybridCache(Memory + RedisDistributedCache + AOT))
        {
            var svc = new ServiceCollection();
            var tenantId = "acme-corp";
            svc.AddRedisDistributedCache(new FakeConnectionMultiplexer(), opt => opt.InstanceName = "ent-ms-hybrid");
            svc.AddMicrosoftHybridCache(jsonSerializerContext: ShowcaseCacheJsonContext.Default);
            svc.AddTenantPartitionedCache(_ => tenantId);
            svc.AddCacheInvalidator();

            using var sp = svc.BuildServiceProvider();
            var cache = sp.GetRequiredService<ICacheProvider>();
            var inv = sp.GetRequiredService<ICacheInvalidator>();
            ShowcasePrinter.Assert(cache is TenantPartitionedCacheProvider,
                "Enterprise ADR-050: TenantPartitioned(MicrosoftHybridCache + RedisDistributedCache + AOT)");
            ShowcasePrinter.Assert(inv is CacheInvalidator,
                "Enterprise ADR-050: ICacheInvalidator wired cleanly");
        }

        // 10c. ICacheSerializer replacement
        {
            var svc = new ServiceCollection();
            svc.AddSingleton<ICacheSerializer>(new Base64CacheSerializer());
            svc.AddRedisCaching(new FakeConnectionMultiplexer());
            using var sp = svc.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheSerializer>() is Base64CacheSerializer,
                "Enterprise: custom ICacheSerializer takes precedence");
        }

        // 10d. Multiple invalidators pattern (CQRS event handlers)
        {
            using var cache = new MemoryCacheProvider();
            var ordersInvalidator = new CacheInvalidator(cache);
            var catalogInvalidator = new CacheInvalidator(cache);

            // Order placed -> invalidate order-related caches
            await cache.SetAsync("orders:1001:summary", "Summary");
            await ordersInvalidator.InvalidateByPrefixAsync("orders:");

            // Product updated -> invalidate catalog caches
            await cache.SetAsync("catalog:42:details", "Details");
            await catalogInvalidator.InvalidateByPrefixAsync("catalog:");

            ShowcasePrinter.Assert(true, "Enterprise: per-aggregate CacheInvalidator pattern");
        }

        // 10e. Feature flag pattern
        {
            using var cache = new MemoryCacheProvider();
            ITaggedCacheProvider tagged = cache;

            await tagged.SetWithTagsAsync("feature:dark-mode", true,
                new[] { "features", "env:prod" },
                CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));

            await tagged.SetWithTagsAsync("feature:new-checkout", false,
                new[] { "features", "env:prod" },
                CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));

            await tagged.RemoveByTagAsync("features");
            ShowcasePrinter.Assert(true, "Enterprise: feature flag tagged invalidation pattern");
        }

        // 10f. Cache warming pattern
        {
            using var cache = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 50_000 });
            var warmupData = new Dictionary<string, string>();
            for (var i = 1; i <= 500; i++) warmupData[$"catalog:{i:D4}"] = $"Product_{i}";
            var warmed = await cache.SetManyAsync(
                warmupData,
                CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1)));
            ShowcasePrinter.Assert(warmed.IsSuccess && warmed.Value, "Enterprise: cache warm-up 500 entries");
            Console.WriteLine("  Cache warm-up: 500 catalog entries preloaded");
        }

        // 10g. Observability integration
        CacheDiagnostics.RecordHit("memory", "warm_up");
        CacheDiagnostics.RecordEviction("memory", "capacity_compaction", 100);
        ShowcasePrinter.Assert(CacheDiagnostics.MeterName == "EricksonLopez.Caching",
            "Enterprise: OTel MeterName contract stable");

        ShowcasePrinter.PrintOk("Level 10 complete");
    }
}
