// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using EricksonLopez.Result;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace EricksonLopez.Caching.Benchmarks;

public sealed record BenchmarkItem(int Id, string Name);

[JsonSerializable(typeof(BenchmarkItem))]
[JsonSerializable(typeof(string))]
internal sealed partial class BenchmarkJsonContext : JsonSerializerContext
{
}

[MemoryDiagnoser]
public class CacheEngineBenchmarks : IDisposable
{
    private MemoryCacheProvider _memoryCache = null!;
    private TenantPartitionedCacheProvider _tenantMemoryCache = null!;
    private ServiceProvider _hybridServices = null!;
    private MicrosoftHybridCacheProvider _msHybridCache = null!;
    private IHybridCacheSerializer<BenchmarkItem> _aotSerializer = null!;
    private BenchmarkItem _sampleItem = null!;
    private ArrayBufferWriter<byte> _bufferWriter = null!;

    [GlobalSetup]
    public void Setup()
    {
        _memoryCache = new MemoryCacheProvider();
        _memoryCache.SetAsync("bench:string", "cached-value", CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1))).GetAwaiter().GetResult();
        _memoryCache.SetAsync("bench:int", 42, CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1))).GetAwaiter().GetResult();

        _tenantMemoryCache = new TenantPartitionedCacheProvider(_memoryCache, static () => "tenant-bench");
        _tenantMemoryCache.SetAsync("profile", "tenant-value", CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(1))).GetAwaiter().GetResult();

        var services = new ServiceCollection();
        services.AddMicrosoftHybridCache(jsonSerializerContext: BenchmarkJsonContext.Default);
        _hybridServices = services.BuildServiceProvider();
        _msHybridCache = _hybridServices.GetRequiredService<MicrosoftHybridCacheProvider>();
        _msHybridCache.GetOrCreateAsync(
            "hybrid:item",
            static _ => Task.FromResult(new BenchmarkItem(1, "bench")),
            HybridCacheEntryOptions.FromDurations(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1))).GetAwaiter().GetResult();

        var factory = new SystemTextJsonHybridCacheSerializerFactory(BenchmarkJsonContext.Default);
        factory.TryCreateSerializer<BenchmarkItem>(out var serializer);
        _aotSerializer = serializer!;
        _sampleItem = new BenchmarkItem(42, "bench-aot");
        _bufferWriter = new ArrayBufferWriter<byte>(256);
    }

    [GlobalCleanup]
    public void Cleanup() => Dispose();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _memoryCache?.Dispose();
            _hybridServices?.Dispose();
        }
    }

    [Benchmark(Baseline = true)]
    public Task<Result<string?>> MemoryCache_GetAsync_StringHit() =>
        _memoryCache.GetAsync<string>("bench:string", CancellationToken.None);

    [Benchmark]
    public Task<Result<int>> MemoryCache_GetOrCreateAsync_IntHit() =>
        _memoryCache.GetOrCreateAsync("bench:int", static _ => Task.FromResult(42), cancellationToken: CancellationToken.None);

    [Benchmark]
    public Task<Result<string?>> TenantPartitioned_GetAsync_StringHit() =>
        _tenantMemoryCache.GetAsync<string>("profile", CancellationToken.None);

    [Benchmark]
    public Task<Result<BenchmarkItem>> MicrosoftHybrid_GetOrCreateAsync_Hit() =>
        _msHybridCache.GetOrCreateAsync("hybrid:item", static _ => Task.FromResult(new BenchmarkItem(1, "bench")), cancellationToken: CancellationToken.None);

    [Benchmark]
    public BenchmarkItem HybridSerializer_RoundTrip_Aot()
    {
        _bufferWriter.Clear();
        _aotSerializer.Serialize(_sampleItem, _bufferWriter);
        return _aotSerializer.Deserialize(new ReadOnlySequence<byte>(_bufferWriter.WrittenMemory));
    }
}
