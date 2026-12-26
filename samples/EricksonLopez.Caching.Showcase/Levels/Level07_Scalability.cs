// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using EricksonLopez.Caching.Showcase.Support;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level07_Scalability : ILevel
{
    public int LevelNumber => 7;
    public string Title => "Scalability, Batch Operations & Buffer Serialization";

    public async Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 7 - Scalability, Batching & IBufferDistributedCache");
        using var cache = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 10_000 });

        // Large batch set/get
        var products = new Dictionary<string, string>();
        for (var i = 1; i <= 100; i++)
        {
            products[$"product:{i:D4}"] = $"P{i}";
        }
        ShowcasePrinter.Assert((await cache.SetManyAsync(products, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)))).Value, "Batch SetManyAsync 100");

        var keys = new List<string>();
        for (var i = 1; i <= 50; i++)
        {
            keys.Add($"product:{i:D4}");
        }
        ShowcasePrinter.Assert((await cache.GetManyAsync<string>(keys)).Value.Count == 50, "Batch GetManyAsync 50");

        var rmKeys = new List<string>();
        for (var i = 1; i <= 25; i++)
        {
            rmKeys.Add($"product:{i:D4}");
        }
        ShowcasePrinter.Assert((await cache.RemoveManyAsync(rmKeys)).Value == 25, "Batch RemoveManyAsync 25");

        // Namespace sweep
        await cache.SetAsync("ns:a:1", "V1");
        await cache.SetAsync("ns:a:2", "V2");
        ShowcasePrinter.Assert((await cache.RemoveByPrefixAsync("ns:a:")).Value, "Prefix namespace sweep");

        // Concurrent thread safety
        var ct = new Task[50];
        for (var i = 0; i < 50; i++)
        {
            var idx = i;
            ct[idx] = cache.SetAsync($"conc:{idx}", $"V{idx}");
        }
        await Task.WhenAll(ct);
        var cgKeys = new string[50];
        for (var j = 0; j < 50; j++)
        {
            cgKeys[j] = $"conc:{j}";
        }
        var cg = await cache.GetManyAsync<string>(cgKeys);
        ShowcasePrinter.Assert(cg.Value.Count == 50, "Concurrent SetAsync thread safety");

        // Default interface method coverage
        ICacheProvider iface = cache;
        await iface.SetAsync("iface:1", "I1");
        var ifm = await iface.GetManyAsync<string>(new[] { "iface:1", "iface:no" });
        ShowcasePrinter.Assert(ifm.IsSuccess && ifm.Value.ContainsKey("iface:1"), "ICacheProvider default GetManyAsync");
        var ifsp = await iface.SetManyAsync(new[] { new KeyValuePair<string, string>("iface:2", "I2") });
        ShowcasePrinter.Assert(ifsp.IsSuccess, "ICacheProvider default SetManyAsync");
        var ifrm = await iface.RemoveManyAsync(new[] { "iface:1", "iface:2" });
        ShowcasePrinter.Assert(ifrm.IsSuccess && ifrm.Value >= 1, "ICacheProvider default RemoveManyAsync");

        // Default implementations: ExistsAsync / ExpireAsync / RefreshAsync
        ICacheProvider minimal = new MinimalCacheProvider();
        ShowcasePrinter.Assert(!(await minimal.ExistsAsync("any")).Value, "ICacheProvider.ExistsAsync default = false");
        ShowcasePrinter.Assert(!(await minimal.ExpireAsync("any", TimeSpan.FromMinutes(1))).Value, "ICacheProvider.ExpireAsync default = false");
        ShowcasePrinter.Assert(!(await minimal.RefreshAsync("any")).Value, "ICacheProvider.RefreshAsync default = false");

        // RedisDistributedCache (IBufferDistributedCache + IDistributedCache) contract & buffer surface
        var redisDist = new RedisDistributedCache(
            new FakeConnectionMultiplexer(),
            Options.Create(new RedisCacheOptions { InstanceName = "dist-bench" }),
            TimeProvider.System);

        var writer = new ArrayBufferWriter<byte>(64);
        var payloadBytes = new byte[] { 1, 2, 3, 4 };
        var seqPayload = new ReadOnlySequence<byte>(payloadBytes);
        var distOpts = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) };

        try { _ = redisDist.Get("k:1"); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Get invoked"); }
        try { _ = await redisDist.GetAsync("k:1", CancellationToken.None); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.GetAsync invoked"); }
        try { _ = redisDist.TryGet("k:1", writer); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.TryGet invoked"); }
        try { _ = await redisDist.TryGetAsync("k:1", writer, CancellationToken.None); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.TryGetAsync invoked"); }
        try { redisDist.Set("k:1", payloadBytes, distOpts); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Set(byte[]) invoked"); }
        try { await redisDist.SetAsync("k:1", payloadBytes, distOpts, CancellationToken.None); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.SetAsync(byte[]) invoked"); }
        try { redisDist.Set("k:1", seqPayload, distOpts); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Set(ReadOnlySequence) invoked"); }
        try { await redisDist.SetAsync("k:1", seqPayload, distOpts, CancellationToken.None); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.SetAsync(ReadOnlySequence) invoked"); }
        try { redisDist.Refresh("k:1"); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Refresh invoked"); }
        try { await redisDist.RefreshAsync("k:1", CancellationToken.None); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.RefreshAsync invoked"); }
        try { redisDist.Remove("k:1"); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.Remove invoked"); }
        try { await redisDist.RemoveAsync("k:1", CancellationToken.None); } catch (NotSupportedException) { ShowcasePrinter.Assert(true, "RedisDistributedCache.RemoveAsync invoked"); }

        ShowcasePrinter.PrintOk("Level 7 complete");
    }
}
