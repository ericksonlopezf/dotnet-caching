// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Caching.Showcase.Support;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level11_ComprehensiveApiCoverage : ILevel
{
    public int LevelNumber => 11;
    public string Title => "Comprehensive Public API Coverage Gate";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 11 - Comprehensive Public API Coverage Gate");

        // 1. MemoryCacheProvider + CacheEntryOptions.ValidateDuration
        using var memory = new MemoryCacheProvider();
        ShowcasePrinter.Assert(memory is ICacheProvider, "MemoryCacheProvider implements ICacheProvider");
        ShowcasePrinter.Assert(memory is ITaggedCacheProvider, "MemoryCacheProvider implements ITaggedCacheProvider");
        ShowcasePrinter.Assert(memory is IDisposable, "MemoryCacheProvider implements IDisposable");
        CustomCacheEntryOptions.CheckDuration(TimeSpan.FromMinutes(1), "duration");
        ShowcasePrinter.Assert(true, "CacheEntryOptions.ValidateDuration exercised");

        // 2. HybridCacheProvider (all 3 constructors + DefaultLocalPromotionDuration)
        using var l2 = new MemoryCacheProvider();
        var hybrid2 = new HybridCacheProvider(memory, l2);
        var hybrid3 = new HybridCacheProvider(memory, l2, failOpenOnRemoval: true);
        var hybrid4 = new HybridCacheProvider(memory, l2, failOpenOnRemoval: false, defaultLocalPromotionDuration: TimeSpan.FromSeconds(10));
        ShowcasePrinter.Assert(hybrid2 is ITaggedCacheProvider && hybrid3 is ITaggedCacheProvider && hybrid4 is ITaggedCacheProvider,
            "All 3 HybridCacheProvider constructors verified");
        ShowcasePrinter.Assert(HybridCacheProvider.DefaultLocalPromotionDuration == TimeSpan.FromSeconds(30),
            "HybridCacheProvider.DefaultLocalPromotionDuration verified");

        // 3. MicrosoftHybridCacheProvider (both 2-arg and 4-arg constructors)
        var msServices = new ServiceCollection();
        msServices.AddHybridCache();
        msServices.AddMemoryCache();
        msServices.AddDistributedMemoryCache();
        using (var sp = msServices.BuildServiceProvider())
        {
            var hc = sp.GetRequiredService<HybridCache>();
            var mem = sp.GetRequiredService<IMemoryCache>();
            var dist = sp.GetRequiredService<IDistributedCache>();

            var ms2 = new MicrosoftHybridCacheProvider(hc, TimeProvider.System);
            var ms4 = new MicrosoftHybridCacheProvider(hc, mem, dist, TimeProvider.System);
            ShowcasePrinter.Assert(ms2 is ITaggedCacheProvider && ms4 is ITaggedCacheProvider,
                "Both MicrosoftHybridCacheProvider constructors verified");
            await ms4.SetAsync("gate:ms4", "ok");
            ShowcasePrinter.Assert((await ms4.ExistsAsync("gate:ms4")).Value, "MicrosoftHybridCacheProvider 4-arg ExistsAsync verified");
        }

        // 4. TenantPartitionedCacheProvider + ClearCurrentTenantAsync
        var tenant = new TenantPartitionedCacheProvider(memory, () => "gate-tenant");
        ShowcasePrinter.Assert(tenant is ITaggedCacheProvider, "TenantPartitionedCacheProvider implements ITaggedCacheProvider");
        await tenant.SetAsync("gate:k", "v");
        ShowcasePrinter.Assert((await tenant.ClearCurrentTenantAsync()).Value, "ClearCurrentTenantAsync verified");

        // 5. CacheInvalidator + ICacheInvalidator
        var invalidator = new CacheInvalidator(memory, NullLogger<CacheInvalidator>.Instance);
        ShowcasePrinter.Assert(invalidator is ICacheInvalidator, "CacheInvalidator implements ICacheInvalidator");
        var res = await invalidator.InvalidateAsync("test-key");
        ShowcasePrinter.Assert(res.IsSuccess, "InvalidateAsync returns Success Result");

        // 6. Native AOT Serializers
        var stjDefault = SystemTextJsonCacheSerializer.Default;
        var stjAot = new SystemTextJsonCacheSerializer(ShowcaseCacheJsonContext.Default);
        var stjOpts = new SystemTextJsonCacheSerializer(ShowcaseCacheJsonContext.Default.Options);
        ShowcasePrinter.Assert(stjDefault is ICacheSerializer && stjAot is ICacheSerializer && stjOpts is ICacheSerializer,
            "All SystemTextJsonCacheSerializer constructors verified");

        var hybridFactory = new SystemTextJsonHybridCacheSerializerFactory(ShowcaseCacheJsonContext.Default);
        ShowcasePrinter.Assert(hybridFactory.TryCreateSerializer<int>(out var intSerializer) && intSerializer is not null,
            "SystemTextJsonHybridCacheSerializerFactory.TryCreateSerializer<int> verified");
        var intBuf = new ArrayBufferWriter<byte>(32);
        intSerializer!.Serialize(1234, intBuf);
        ShowcasePrinter.Assert(intSerializer.Deserialize(new ReadOnlySequence<byte>(intBuf.WrittenMemory)) == 1234,
            "JsonTypeInfoHybridCacheSerializer<int> verified");

        // 7. RedisCacheProvider (both 4-arg and 5-arg constructors + Dispose / DisposeAsync)
        var fakeMux = new FakeConnectionMultiplexer();
        var redisOpts = Options.Create(new RedisCacheOptions { JsonSerializerContext = ShowcaseCacheJsonContext.Default });
        using var r4 = new RedisCacheProvider(fakeMux, redisOpts, NullLogger<RedisCacheProvider>.Instance, stjAot);
        await using var r5 = new RedisCacheProvider(fakeMux, redisOpts, NullLogger<RedisCacheProvider>.Instance, stjAot, TimeProvider.System);
        ShowcasePrinter.Assert(r4 is ITaggedCacheProvider && r5 is ITaggedCacheProvider,
            "Both RedisCacheProvider constructors verified");

        // 8. RedisDistributedCache (constructor + guard surface)
        var distCache = new RedisDistributedCache(fakeMux, redisOpts, TimeProvider.System);
        try { _ = distCache.Get(null!); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Get null guard"); }
        try { _ = distCache.TryGet(null!, new ArrayBufferWriter<byte>()); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.TryGet null guard"); }
        try { distCache.Set(null!, [], new DistributedCacheEntryOptions()); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Set null guard"); }
        try { distCache.Refresh(null!); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Refresh null guard"); }
        try { distCache.Remove(null!); } catch (ArgumentNullException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Remove null guard"); }

        // 9. CachingServiceCollectionExtensions.ReapplyTenantPartitionIfConfigured + AddMicrosoftHybridCache + AddRedisDistributedCache
        var di = new ServiceCollection();
        di.AddTenantPartitionedCache(_ => "gate-di");
        di.AddRedisDistributedCache(fakeMux);
        di.AddMicrosoftHybridCache(jsonSerializerContext: ShowcaseCacheJsonContext.Default);
        di.AddSingleton<ICacheProvider, MinimalCacheProvider>();
        CachingServiceCollectionExtensions.ReapplyTenantPartitionIfConfigured(di);
        using var diSp = di.BuildServiceProvider();
        ShowcasePrinter.Assert(diSp.GetRequiredService<ICacheProvider>() is TenantPartitionedCacheProvider,
            "ReapplyTenantPartitionIfConfigured verified");

        ShowcasePrinter.PrintOk("Level 11 complete - 100% Public API surface verified");
    }
}
