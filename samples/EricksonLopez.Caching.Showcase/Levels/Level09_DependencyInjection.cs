// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Caching.Showcase.Support;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level09_DependencyInjection : ILevel
{
    public int LevelNumber => 9;
    public string Title => "Dependency Injection & Official Satellite Adapters";

    public Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 9 - Dependency Injection (All Extension Methods)");

        // 9a. AddMemoryCacheProvider() + AddCacheInvalidator()
        {
            var s = new ServiceCollection();
            s.AddMemoryCacheProvider();
            s.AddCacheInvalidator();
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheProvider>() is MemoryCacheProvider, "AddMemoryCacheProvider()");
            ShowcasePrinter.Assert(sp.GetRequiredService<ITaggedCacheProvider>() is MemoryCacheProvider, "ITaggedCacheProvider from Memory");
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheInvalidator>() is CacheInvalidator, "AddCacheInvalidator()");
        }

        // 9b. AddMemoryCacheProvider(Action<MemoryCacheOptions>)
        {
            var s = new ServiceCollection();
            s.AddMemoryCacheProvider(o =>
            {
                o.MaxCapacity = 5_000;
                o.CompactPercentage = 0.20;
                o.DefaultAbsoluteExpiration = TimeSpan.FromMinutes(15);
                o.ExpirationScanFrequency = TimeSpan.FromMinutes(5);
            });
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheProvider>() is MemoryCacheProvider, "AddMemoryCacheProvider(configure)");
        }

        // 9c. AddCacheInvalidator<TInvalidator>() generic overload
        {
            var s = new ServiceCollection();
            s.AddMemoryCacheProvider();
            s.AddCacheInvalidator<CustomCacheInvalidator>();
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheInvalidator>() is CustomCacheInvalidator, "AddCacheInvalidator<T>()");
        }

        // 9d. AddHybridCache
        {
            var s = new ServiceCollection();
            s.AddMemoryCacheProvider();
            s.AddHybridCache(
                localCacheFactory: sp2 => sp2.GetRequiredService<MemoryCacheProvider>(),
                distributedCacheFactory: sp2 => sp2.GetRequiredService<MemoryCacheProvider>());
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheProvider>() is HybridCacheProvider, "AddHybridCache -> HybridCacheProvider");
            ShowcasePrinter.Assert(sp.GetRequiredService<ITaggedCacheProvider>() is HybridCacheProvider, "AddHybridCache -> ITaggedCacheProvider");
        }

        // 9e. AddMicrosoftHybridCache + AOT JsonSerializerContext + AddTenantPartitionedCache + ReapplyTenantPartitionIfConfigured
        {
            var s = new ServiceCollection();
            s.AddTenantPartitionedCache(_ => "tenant-demo");
            s.AddMicrosoftHybridCache(
                configure: o => o.MaximumPayloadBytes = 1024 * 1024,
                jsonSerializerContext: ShowcaseCacheJsonContext.Default);
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheProvider>() is TenantPartitionedCacheProvider,
                "AddMicrosoftHybridCache automatically preserved prior AddTenantPartitionedCache");
            ShowcasePrinter.Assert(sp.GetRequiredService<MicrosoftHybridCacheProvider>() is not null,
                "AddMicrosoftHybridCache registered MicrosoftHybridCacheProvider");
        }

        // 9f. Explicit ReapplyTenantPartitionIfConfigured after registering custom ICacheProvider
        {
            var s = new ServiceCollection();
            s.AddMemoryCacheProvider();
            s.AddTenantPartitionedCache(_ => "tenant-reapplied");
            s.AddSingleton<ICacheProvider, MinimalCacheProvider>();
            CachingServiceCollectionExtensions.ReapplyTenantPartitionIfConfigured(s);
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheProvider>() is TenantPartitionedCacheProvider,
                "ReapplyTenantPartitionIfConfigured re-wraps latest ICacheProvider");
        }

        // 9g. AddRedisCaching(Action<RedisCacheOptions>) - overload 1
        {
            var s = new ServiceCollection();
            s.AddRedisCaching(o =>
            {
                o.Configuration = "localhost:6379,abortConnect=false";
                o.InstanceName = "showcase";
                o.MaxRetries = 3;
                o.RetryDelay = TimeSpan.FromMilliseconds(100);
                o.LockTimeout = TimeSpan.FromSeconds(30);
                o.LockRetryInterval = TimeSpan.FromMilliseconds(50);
                o.MaxLockWaitTime = TimeSpan.FromSeconds(30);
                o.DefaultAbsoluteExpiration = TimeSpan.FromMinutes(5);
                o.Database = 0;
                o.FailOpen = false;
                o.JsonSerializerContext = ShowcaseCacheJsonContext.Default;
                o.Serializer = new SystemTextJsonCacheSerializer(ShowcaseCacheJsonContext.Default);
            });
            ShowcasePrinter.Assert(s.Count > 0, "AddRedisCaching(Action<RedisCacheOptions>)");
        }

        // 9h. AddRedisCaching(IConnectionMultiplexer, Action) - overload 2
        {
            var s = new ServiceCollection();
            var fake = new FakeConnectionMultiplexer();
            s.AddRedisCaching(fake, o => { o.InstanceName = "v2"; o.FailOpen = true; });
            s.AddRedisCaching(fake, configure: null);
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheProvider>() is RedisCacheProvider,
                "AddRedisCaching(IConnectionMultiplexer, configure/null)");
        }

        // 9i. AddRedisCaching(Func<IServiceProvider, IConnectionMultiplexer>, Action) - overload 3
        {
            var s = new ServiceCollection();
            s.AddSingleton<IConnectionMultiplexer>(new FakeConnectionMultiplexer());
            s.AddRedisCaching(sp2 => sp2.GetRequiredService<IConnectionMultiplexer>(), o => { o.InstanceName = "factory"; o.MaxRetries = 2; });
            s.AddRedisCaching(sp2 => sp2.GetRequiredService<IConnectionMultiplexer>(), configure: null);
            using var sp = s.BuildServiceProvider();
            ShowcasePrinter.Assert(sp.GetRequiredService<ICacheSerializer>() is SystemTextJsonCacheSerializer,
                "AddRedisCaching(factory) + ICacheSerializer TryAddSingleton");
        }

        // 9j. AddRedisDistributedCache - all 3 overloads (preserves active ICacheProvider)
        {
            var s1 = new ServiceCollection();
            s1.AddRedisDistributedCache(o =>
            {
                o.Configuration = "localhost:6379,abortConnect=false";
                o.InstanceName = "ms-hybrid-l2";
            });
            ShowcasePrinter.Assert(s1.Count > 0, "AddRedisDistributedCache(Action<RedisCacheOptions>)");

            var s2 = new ServiceCollection();
            s2.AddMemoryCacheProvider();
            s2.AddRedisDistributedCache(new FakeConnectionMultiplexer(), o => o.InstanceName = "l2-mux");
            using var sp2 = s2.BuildServiceProvider();
            ShowcasePrinter.Assert(sp2.GetRequiredService<IDistributedCache>() is RedisDistributedCache,
                "AddRedisDistributedCache(IConnectionMultiplexer) registers IDistributedCache");
            ShowcasePrinter.Assert(sp2.GetRequiredService<IBufferDistributedCache>() is RedisDistributedCache,
                "AddRedisDistributedCache registers IBufferDistributedCache");
            ShowcasePrinter.Assert(sp2.GetRequiredService<ICacheProvider>() is MemoryCacheProvider,
                "AddRedisDistributedCache preserves existing ICacheProvider");

            var s3 = new ServiceCollection();
            s3.AddSingleton<IConnectionMultiplexer>(new FakeConnectionMultiplexer());
            s3.AddRedisDistributedCache(sp3 => sp3.GetRequiredService<IConnectionMultiplexer>(), o => o.Database = 2);
            using var sp3 = s3.BuildServiceProvider();
            ShowcasePrinter.Assert(sp3.GetRequiredService<RedisDistributedCache>() is not null,
                "AddRedisDistributedCache(Func<IServiceProvider, IConnectionMultiplexer>)");
        }

        ShowcasePrinter.PrintOk("Level 9 complete");
        return Task.CompletedTask;
    }
}
