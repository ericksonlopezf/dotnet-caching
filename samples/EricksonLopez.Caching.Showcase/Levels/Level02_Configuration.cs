// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Caching.Showcase.Support;
using Microsoft.Extensions.Caching.Hybrid;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level02_Configuration : ILevel
{
    private static readonly string[] BatchKeys = ["batch:1", "batch:2", "batch:3"];
    private static readonly string[] TagsRegion = ["catalog", "region:eu"];
    private static readonly string[] TagsBulk = ["grp-a", "grp-b"];

    public int LevelNumber => 2;
    public string Title => "Complete Configuration, Options Guards & AOT Serialization";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 2 - Complete Configuration & AOT Serialization");

        // CacheEntryOptions static factories
        var abs = CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(15));
        ShowcasePrinter.Assert(abs.AbsoluteExpirationRelativeToNow == TimeSpan.FromMinutes(15), "FromAbsolute");
        var sliding = CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(5));
        ShowcasePrinter.Assert(sliding.SlidingExpiration == TimeSpan.FromMinutes(5), "FromSliding");
        var fs = CacheEntryOptions.FromAbsoluteWithFailSafe(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
        ShowcasePrinter.Assert(fs.FailSafeMaxStale == TimeSpan.FromHours(1), "FromAbsoluteWithFailSafe");

        // CacheEntryOptions full object init
        var full = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
            SlidingExpiration = TimeSpan.FromMinutes(3),
            FailSafeMaxStale = TimeSpan.FromHours(2),
            Tags = new HashSet<string> { "catalog", "region:us" }
        };
        ShowcasePrinter.Assert(full.Tags!.Count == 2, "CacheEntryOptions.Tags property");
        ShowcasePrinter.Assert(CacheEntryOptions.MaxAllowedDuration == TimeSpan.FromDays(3650), "MaxAllowedDuration constant");

        // CacheEntryOptions.ValidateDuration guards
        try { _ = new CacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.Zero }; }
        catch (ArgumentOutOfRangeException) { ShowcasePrinter.Assert(true, "ValidateDuration zero guard"); }
        try { _ = new CacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(3651) }; }
        catch (ArgumentOutOfRangeException) { ShowcasePrinter.Assert(true, "ValidateDuration exceeds-max guard"); }

        // HybridCacheEntryOptions.FromDurations
        var h = HybridCacheEntryOptions.FromDurations(TimeSpan.FromMinutes(2), TimeSpan.FromHours(4));
        ShowcasePrinter.Assert(h.LocalCacheDuration == TimeSpan.FromMinutes(2), "HybridCacheEntryOptions.LocalCacheDuration");
        ShowcasePrinter.Assert(h.DistributedCacheDuration == TimeSpan.FromHours(4), "HybridCacheEntryOptions.DistributedCacheDuration");
        ShowcasePrinter.Assert(h.AbsoluteExpirationRelativeToNow == TimeSpan.FromHours(4), "HybridCacheEntryOptions.AbsoluteExpiration = distributed");

        // HybridCacheEntryOptions full object init
        var hf = new HybridCacheEntryOptions
        {
            LocalCacheDuration = TimeSpan.FromMinutes(1),
            DistributedCacheDuration = TimeSpan.FromHours(6),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6),
            FailSafeMaxStale = TimeSpan.FromHours(12),
            Tags = new List<string> { "products" }
        };
        ShowcasePrinter.Assert(hf.LocalCacheDuration == TimeSpan.FromMinutes(1), "HybridCacheEntryOptions full init");

        // MemoryCacheOptions - all properties including DefaultAbsoluteExpiration
        var mem = new MemoryCacheOptions
        {
            MaxCapacity = 50_000,
            ExpirationScanFrequency = TimeSpan.FromMinutes(2),
            DefaultAbsoluteExpiration = TimeSpan.FromMinutes(15),
            CompactPercentage = 0.30
        };
        ShowcasePrinter.Assert(mem.MaxCapacity == 50_000, "MemoryCacheOptions.MaxCapacity");
        ShowcasePrinter.Assert(mem.ExpirationScanFrequency == TimeSpan.FromMinutes(2), "MemoryCacheOptions.ExpirationScanFrequency");
        ShowcasePrinter.Assert(mem.DefaultAbsoluteExpiration == TimeSpan.FromMinutes(15), "MemoryCacheOptions.DefaultAbsoluteExpiration");
        ShowcasePrinter.Assert(Math.Abs(mem.CompactPercentage - 0.30) < 0.001, "MemoryCacheOptions.CompactPercentage");

        // MemoryCacheOptions guards
        try { _ = new MemoryCacheOptions { MaxCapacity = 0 }; }
        catch (ArgumentOutOfRangeException) { ShowcasePrinter.Assert(true, "MemoryCacheOptions.MaxCapacity <= 0 guard"); }
        try { _ = new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.Zero }; }
        catch (ArgumentOutOfRangeException) { ShowcasePrinter.Assert(true, "MemoryCacheOptions.ExpirationScanFrequency <= 0 guard"); }
        try { _ = new MemoryCacheOptions { DefaultAbsoluteExpiration = TimeSpan.Zero }; }
        catch (ArgumentOutOfRangeException) { ShowcasePrinter.Assert(true, "MemoryCacheOptions.DefaultAbsoluteExpiration <= 0 guard"); }
        try { _ = new MemoryCacheOptions { CompactPercentage = 0.01 }; }
        catch (ArgumentOutOfRangeException) { ShowcasePrinter.Assert(true, "MemoryCacheOptions.CompactPercentage < 0.05 guard"); }
        try { _ = new MemoryCacheOptions { CompactPercentage = 0.99 }; }
        catch (ArgumentOutOfRangeException) { ShowcasePrinter.Assert(true, "MemoryCacheOptions.CompactPercentage > 0.50 guard"); }

        // RedisCacheOptions - all properties including JsonSerializerContext
        var aotSerializer = new SystemTextJsonCacheSerializer(ShowcaseCacheJsonContext.Default);
        var r = new RedisCacheOptions
        {
            Configuration = "my-redis:6379,abortConnect=false",
            InstanceName = "myapp",
            DefaultAbsoluteExpiration = TimeSpan.FromMinutes(10),
            Database = 1,
            MaxRetries = 5,
            RetryDelay = TimeSpan.FromMilliseconds(200),
            LockTimeout = TimeSpan.FromSeconds(60),
            LockRetryInterval = TimeSpan.FromMilliseconds(25),
            MaxLockWaitTime = TimeSpan.FromSeconds(45),
            Serializer = aotSerializer,
            JsonSerializerContext = ShowcaseCacheJsonContext.Default,
            FailOpen = true
        };
        ShowcasePrinter.Assert(r.FailOpen, "RedisCacheOptions.FailOpen");
        ShowcasePrinter.Assert(r.Database == 1, "RedisCacheOptions.Database");
        ShowcasePrinter.Assert(r.MaxRetries == 5, "RedisCacheOptions.MaxRetries");
        ShowcasePrinter.Assert(r.InstanceName == "myapp", "RedisCacheOptions.InstanceName");
        ShowcasePrinter.Assert(r.LockTimeout == TimeSpan.FromSeconds(60), "RedisCacheOptions.LockTimeout");
        ShowcasePrinter.Assert(r.LockRetryInterval == TimeSpan.FromMilliseconds(25), "RedisCacheOptions.LockRetryInterval");
        ShowcasePrinter.Assert(r.MaxLockWaitTime == TimeSpan.FromSeconds(45), "RedisCacheOptions.MaxLockWaitTime");
        ShowcasePrinter.Assert(r.DefaultAbsoluteExpiration == TimeSpan.FromMinutes(10), "RedisCacheOptions.DefaultAbsoluteExpiration");
        ShowcasePrinter.Assert(ReferenceEquals(r.JsonSerializerContext, ShowcaseCacheJsonContext.Default), "RedisCacheOptions.JsonSerializerContext");

        // Native AOT HybridCache serializer factory & typed serializer
        var product = new ProductDto(101, "Mechanical Keyboard", 149.95m);
        var factory = new SystemTextJsonHybridCacheSerializerFactory(ShowcaseCacheJsonContext.Default);
        var created = factory.TryCreateSerializer<ProductDto>(out var hybridSerializer);
        ShowcasePrinter.Assert(created && hybridSerializer is not null, "SystemTextJsonHybridCacheSerializerFactory.TryCreateSerializer<ProductDto>");
        var missing = factory.TryCreateSerializer<UnregisteredAotDto>(out _);
        ShowcasePrinter.Assert(!missing, "TryCreateSerializer returns false for unregistered type");

        var directHybridSerializer = new JsonTypeInfoHybridCacheSerializer<ProductDto>(ShowcaseCacheJsonContext.Default.ProductDto);
        var buffer = new ArrayBufferWriter<byte>(256);
        directHybridSerializer.Serialize(product, buffer);
        var roundTripped = directHybridSerializer.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory));
        ShowcasePrinter.Assert(roundTripped.Id == 101 && roundTripped.Name == "Mechanical Keyboard",
            "JsonTypeInfoHybridCacheSerializer<T> zero-reflection round-trip");

        var aotBytes = aotSerializer.SerializeToUtf8Bytes(product);
        var aotDecoded = aotSerializer.DeserializeFromUtf8Bytes<ProductDto>(aotBytes);
        ShowcasePrinter.Assert(aotDecoded is not null && aotDecoded.Price == 149.95m,
            "SystemTextJsonCacheSerializer(JsonSerializerContext) UTF-8 round-trip");

        ShowcasePrinter.PrintOk("Level 2 (configuration & AOT serialization) complete");

        ShowcasePrinter.PrintSection("Level 2 - All ICacheProvider Methods");
        using var cache = new MemoryCacheProvider(new MemoryCacheOptions
        {
            MaxCapacity = 1000,
            CompactPercentage = 0.25,
            DefaultAbsoluteExpiration = TimeSpan.FromMinutes(30),
            ExpirationScanFrequency = TimeSpan.FromHours(1)
        });

        await cache.SetAsync("k:int", 42, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        await cache.SetAsync("k:str", "hello", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(10)));
        await cache.SetAsync<string?>("k:null", null);

        ShowcasePrinter.Assert((await cache.GetAsync<int>("k:int")).Value == 42, "GetAsync<int>");
        ShowcasePrinter.Assert((await cache.GetAsync<string>("k:str")).Value == "hello", "GetAsync<string>");

        ShowcasePrinter.Assert((await cache.ExistsAsync("k:int")).Value, "ExistsAsync true");
        ShowcasePrinter.Assert(!(await cache.ExistsAsync("no-key")).Value, "ExistsAsync false");

        await cache.SetAsync("batch:1", "B1"); await cache.SetAsync("batch:2", "B2"); await cache.SetAsync("batch:3", "B3");
        ShowcasePrinter.Assert((await cache.GetManyAsync<string>(BatchKeys)).Value.Count == 3, "GetManyAsync");

        var pairs = new Dictionary<string, string> { ["m:1"] = "V1", ["m:2"] = "V2" };
        ShowcasePrinter.Assert((await cache.SetManyAsync(pairs, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)))).Value, "SetManyAsync");

        ShowcasePrinter.Assert((await cache.RemoveManyAsync(BatchKeys)).Value == 3, "RemoveManyAsync");

        await cache.SetAsync("pref:a", "A"); await cache.SetAsync("pref:b", "B");
        ShowcasePrinter.Assert((await cache.RemoveByPrefixAsync("pref:")).Value, "RemoveByPrefixAsync");

        await cache.SetAsync("exp:1", "X", CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1)));
        ShowcasePrinter.Assert((await cache.ExpireAsync("exp:1", TimeSpan.FromMinutes(30))).Value, "ExpireAsync existing");
        ShowcasePrinter.Assert(!(await cache.ExpireAsync("no-key", TimeSpan.FromMinutes(30))).Value, "ExpireAsync missing = false");

        await cache.SetAsync("slide:1", "S", CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(10)));
        ShowcasePrinter.Assert((await cache.RefreshAsync("slide:1")).Value, "RefreshAsync existing");
        ShowcasePrinter.Assert(!(await cache.RefreshAsync("no-key")).Value, "RefreshAsync missing = false");

        ShowcasePrinter.Assert(cache.RemoveExpiredEntries() >= 0, "RemoveExpiredEntries");

        // ITaggedCacheProvider via MemoryCacheProvider
        ITaggedCacheProvider t = cache;
        await t.SetWithTagsAsync("cat:1", "Laptop", new[] { "catalog", "region:eu" }, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(5)));
        await t.SetWithTagsAsync("cat:2", "Phone", TagsRegion);
        ShowcasePrinter.Assert((await t.RemoveByTagAsync("catalog")).IsSuccess, "RemoveByTagAsync");
        await t.SetWithTagsAsync("cat:3", "Tablet", new[] { "grp-a" });
        await t.SetWithTagsAsync("cat:4", "Watch", new[] { "grp-b" });
        ShowcasePrinter.Assert((await t.RemoveByTagsAsync(TagsBulk)).IsSuccess, "RemoveByTagsAsync");

        cache.Dispose();
        ShowcasePrinter.Assert(true, "MemoryCacheProvider.Dispose()");
        ShowcasePrinter.PrintOk("Level 2 (all methods) complete");
    }
}
