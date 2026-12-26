// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;
using Xunit.Abstractions;

namespace EricksonLopez.Caching.Tests;

/// <summary>
/// Performance and contention benchmarks measuring latency (p50, p95, p99), throughput,
/// memory allocations, and scalability across 1, 2, 4, 8, 16, 32, 64, 128 concurrent threads.
/// </summary>
[Collection("SequentialTelemetryAndBenchmarks")]
public sealed class MemoryCacheBenchmarks
{
    private readonly ITestOutputHelper _output;

    public MemoryCacheBenchmarks(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Benchmark_MemoryCache_Operations_ThroughputAndLatency()
    {
        var provider = new MemoryCacheProvider();
        const int iterations = 50_000;
        var latencies = new double[iterations];

        // 1. Benchmark: SetAsync
        var setWatch = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            var opWatch = Stopwatch.StartNew();
            await provider.SetAsync($"bench:{i}", $"value_{i}");
            latencies[i] = opWatch.Elapsed.TotalMicroseconds;
        }
        setWatch.Stop();

        Array.Sort(latencies);
        var setP50 = latencies[(int)(iterations * 0.50)];
        var setP95 = latencies[(int)(iterations * 0.95)];
        var setP99 = latencies[(int)(iterations * 0.99)];
        var setThroughput = iterations / setWatch.Elapsed.TotalSeconds;

        _output.WriteLine($"[BENCHMARK] SetAsync: {setThroughput:N0} ops/sec | p50: {setP50:F2}µs | p95: {setP95:F2}µs | p99: {setP99:F2}µs");

        // 2. Benchmark: GetAsync (Hit)
        var hitWatch = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            var opWatch = Stopwatch.StartNew();
            await provider.GetAsync<string>($"bench:{i}");
            latencies[i] = opWatch.Elapsed.TotalMicroseconds;
        }
        hitWatch.Stop();

        Array.Sort(latencies);
        var hitP50 = latencies[(int)(iterations * 0.50)];
        var hitP95 = latencies[(int)(iterations * 0.95)];
        var hitP99 = latencies[(int)(iterations * 0.99)];
        var hitThroughput = iterations / hitWatch.Elapsed.TotalSeconds;

        _output.WriteLine($"[BENCHMARK] GetAsync (Hit): {hitThroughput:N0} ops/sec | p50: {hitP50:F2}µs | p95: {hitP95:F2}µs | p99: {hitP99:F2}µs");

        // 3. Benchmark: GetAsync (Miss)
        var missWatch = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            var opWatch = Stopwatch.StartNew();
            await provider.GetAsync<string>($"missing:{i}");
            latencies[i] = opWatch.Elapsed.TotalMicroseconds;
        }
        missWatch.Stop();

        Array.Sort(latencies);
        var missP50 = latencies[(int)(iterations * 0.50)];
        var missP95 = latencies[(int)(iterations * 0.95)];
        var missP99 = latencies[(int)(iterations * 0.99)];
        var missThroughput = iterations / missWatch.Elapsed.TotalSeconds;

        _output.WriteLine($"[BENCHMARK] GetAsync (Miss): {missThroughput:N0} ops/sec | p50: {missP50:F2}µs | p95: {missP95:F2}µs | p99: {missP99:F2}µs");

        // Asserts to ensure healthy throughput
        hitThroughput.Should().BeGreaterThan(50_000, "GetAsync hit throughput should exceed 50k ops/sec in-memory");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public async Task Benchmark_Contention_Scaling(int threadCount)
    {
        var provider = new MemoryCacheProvider();
        // Pre-populate 1,000 keys
        for (var i = 0; i < 1_000; i++)
        {
            await provider.SetAsync($"scale:{i}", $"value_{i}");
        }

        const int opsPerThread = 2_000;
        var totalOps = threadCount * opsPerThread;
        var latencies = new ConcurrentBag<double>();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var gen0Before = GC.CollectionCount(0);
        var gen1Before = GC.CollectionCount(1);
        var gen2Before = GC.CollectionCount(2);
        var gcInfoBefore = GC.GetGCMemoryInfo();

        var watch = Stopwatch.StartNew();
        var tasks = Enumerable.Range(0, threadCount).Select(t => Task.Run(async () =>
        {
            var rnd = new Random(t);
            for (var i = 0; i < opsPerThread; i++)
            {
                var key = $"scale:{rnd.Next(1_000)}";
                var opWatch = Stopwatch.StartNew();
                if (i % 10 == 0)
                {
                    await provider.SetAsync(key, $"updated_{t}_{i}");
                }
                else
                {
                    await provider.GetAsync<string>(key);
                }
                latencies.Add(opWatch.Elapsed.TotalMicroseconds);
            }
        }));

        await Task.WhenAll(tasks);
        watch.Stop();

        var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        var gen0After = GC.CollectionCount(0);
        var gen1After = GC.CollectionCount(1);
        var gen2After = GC.CollectionCount(2);
        var gcInfoAfter = GC.GetGCMemoryInfo();

        var totalAllocated = Math.Max(0, allocAfter - allocBefore);
        var gen0Count = Math.Max(0, gen0After - gen0Before);
        var gen1Count = Math.Max(0, gen1After - gen1Before);
        var gen2Count = Math.Max(0, gen2After - gen2Before);
        var lohBefore = gcInfoBefore.GenerationInfo.Length > 3 ? gcInfoBefore.GenerationInfo[3].SizeAfterBytes : 0;
        var lohAfter = gcInfoAfter.GenerationInfo.Length > 3 ? gcInfoAfter.GenerationInfo[3].SizeAfterBytes : 0;
        var lohDiff = Math.Max(0, lohAfter - lohBefore);

        var sorted = latencies.OrderBy(x => x).ToArray();
        var mean = sorted.Average();
        var p50 = sorted[(int)(sorted.Length * 0.50)];
        var p95 = sorted[(int)(sorted.Length * 0.95)];
        var p99 = sorted[(int)(sorted.Length * 0.99)];
        var p999 = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.999))];
        var throughput = totalOps / watch.Elapsed.TotalSeconds;
        var bytesPerOp = totalOps > 0 ? (double)totalAllocated / totalOps : 0;

        _output.WriteLine($"[CONTENTION] Threads: {threadCount,3} | Total Ops: {totalOps,7} | Duration: {watch.ElapsedMilliseconds,5}ms | Throughput: {throughput,10:N0} ops/s | mean: {mean,6:F2}µs | p50: {p50,6:F2}µs | p95: {p95,6:F2}µs | p99: {p99,6:F2}µs | p99.9: {p999,7:F2}µs | Alloc: {totalAllocated / (1024.0 * 1024.0),6:F2} MB ({bytesPerOp,6:F1} B/op) | Gen0/1/2: {gen0Count}/{gen1Count}/{gen2Count} | LOH: {lohDiff / 1024.0,5:F1} KB");

        throughput.Should().BeGreaterThan(10_000);
    }

    [Fact]
    public async Task Benchmark_ExtendedOperations_Serialization_And_MemoryCardinalityProfile()
    {
        using var provider = new MemoryCacheProvider();
        var serializer = SystemTextJsonCacheSerializer.Default;
        const int n = 20_000;
        var lat = new double[n];

        // Warmup
        await provider.SetAsync("warm", "val");
        await provider.GetAsync<string>("warm");
        _ = serializer.Deserialize<string>(serializer.Serialize("warm"));

        // 1. Exact single-thread bytes/op for GetAsync Hit
        var b0 = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            await provider.GetAsync<string>("warm");
            lat[i] = sw.Elapsed.TotalMicroseconds;
        }
        var getHitBytesPerOp = (GC.GetAllocatedBytesForCurrentThread() - b0) / (double)n;
        Array.Sort(lat);
        _output.WriteLine($"[EXT-BENCH] GetAsync(Hit) ExactAlloc: {getHitBytesPerOp:F1} B/op | mean: {lat.Average():F2}µs | p50: {lat[n / 2]:F2}µs | p95: {lat[(int)(n * 0.95)]:F2}µs | p99: {lat[(int)(n * 0.99)]:F2}µs | p99.9: {lat[(int)(n * 0.999)]:F2}µs");

        // 2. GetOrCreateAsync (Hit & Miss) and RemoveAsync
        b0 = GC.GetAllocatedBytesForCurrentThread();
        var gocWatch = Stopwatch.StartNew();
        for (var i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            await provider.GetOrCreateAsync($"goc:{i}", _ => Task.FromResult($"computed_{i}"));
            lat[i] = sw.Elapsed.TotalMicroseconds;
        }
        gocWatch.Stop();
        var gocBytesPerOp = (GC.GetAllocatedBytesForCurrentThread() - b0) / (double)n;
        Array.Sort(lat);
        _output.WriteLine($"[EXT-BENCH] GetOrCreateAsync(Miss): {n / gocWatch.Elapsed.TotalSeconds:N0} ops/s | {gocBytesPerOp:F1} B/op | mean: {lat.Average():F2}µs | p50: {lat[n / 2]:F2}µs | p95: {lat[(int)(n * 0.95)]:F2}µs | p99: {lat[(int)(n * 0.99)]:F2}µs | p99.9: {lat[(int)(n * 0.999)]:F2}µs");

        b0 = GC.GetAllocatedBytesForCurrentThread();
        var remWatch = Stopwatch.StartNew();
        for (var i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            await provider.RemoveAsync($"goc:{i}");
            lat[i] = sw.Elapsed.TotalMicroseconds;
        }
        remWatch.Stop();
        var remBytesPerOp = (GC.GetAllocatedBytesForCurrentThread() - b0) / (double)n;
        Array.Sort(lat);
        _output.WriteLine($"[EXT-BENCH] RemoveAsync: {n / remWatch.Elapsed.TotalSeconds:N0} ops/s | {remBytesPerOp:F1} B/op | mean: {lat.Average():F2}µs | p50: {lat[n / 2]:F2}µs | p95: {lat[(int)(n * 0.95)]:F2}µs | p99: {lat[(int)(n * 0.99)]:F2}µs | p99.9: {lat[(int)(n * 0.999)]:F2}µs");

        // 3. SystemTextJsonCacheSerializer Serialize & Deserialize
        var samplePayload = new { Id = 42, Tenant = "acme", Roles = new[] { "admin", "auditor" }, Active = true };
        b0 = GC.GetAllocatedBytesForCurrentThread();
        var serWatch = Stopwatch.StartNew();
        var json = string.Empty;
        for (var i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            json = serializer.Serialize(samplePayload);
            lat[i] = sw.Elapsed.TotalMicroseconds;
        }
        serWatch.Stop();
        var serBytes = (GC.GetAllocatedBytesForCurrentThread() - b0) / (double)n;
        Array.Sort(lat);
        _output.WriteLine($"[EXT-BENCH] Serializer.Serialize: {n / serWatch.Elapsed.TotalSeconds:N0} ops/s | {serBytes:F1} B/op | mean: {lat.Average():F2}µs | p50: {lat[n / 2]:F2}µs | p99: {lat[(int)(n * 0.99)]:F2}µs | p99.9: {lat[(int)(n * 0.999)]:F2}µs");

        b0 = GC.GetAllocatedBytesForCurrentThread();
        var deserWatch = Stopwatch.StartNew();
        for (var i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            _ = serializer.Deserialize<System.Text.Json.JsonElement>(json);
            lat[i] = sw.Elapsed.TotalMicroseconds;
        }
        deserWatch.Stop();
        var deserBytes = (GC.GetAllocatedBytesForCurrentThread() - b0) / (double)n;
        Array.Sort(lat);
        _output.WriteLine($"[EXT-BENCH] Serializer.Deserialize: {n / deserWatch.Elapsed.TotalSeconds:N0} ops/s | {deserBytes:F1} B/op | mean: {lat.Average():F2}µs | p50: {lat[n / 2]:F2}µs | p99: {lat[(int)(n * 0.99)]:F2}µs | p99.9: {lat[(int)(n * 0.999)]:F2}µs");

        // 4. Section 13 Managed Heap Cardinality Profile (1, 10K, 100K, and 1M keys with MaxCapacity=100K boundedness)
        foreach (var count in new[] { 1, 10_000, 100_000 })
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
            using var mem = new MemoryCacheProvider();
            for (var i = 0; i < count; i++)
            {
                await mem.SetAsync($"card:{i}", "payload_data_0123456789");
            }
            var heapAfter = GC.GetTotalMemory(forceFullCollection: true);
            var deltaBytes = Math.Max(0, heapAfter - heapBefore);
            _output.WriteLine($"[MEMORY-PROFILE] Unbounded Keys: {count,7:N0} | Retained Heap Delta: {deltaBytes / (1024.0 * 1024.0),6:F2} MB ({(double)deltaBytes / count,6:F1} B/entry)");
        }

        // 1M writes into bounded MaxCapacity=50,000 cache proving O(MaxCapacity) bounded heap
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var boundedBefore = GC.GetTotalMemory(forceFullCollection: true);
        using (var bounded = new MemoryCacheProvider(new MemoryCacheOptions { MaxCapacity = 50_000, CompactPercentage = 0.25 }))
        {
            for (var i = 0; i < 200_000; i++)
            {
                await bounded.SetAsync($"bounded:{i}", "payload_data_0123456789");
            }
            var boundedAfter = GC.GetTotalMemory(forceFullCollection: true);
            var boundedDeltaMb = Math.Max(0, boundedAfter - boundedBefore) / (1024.0 * 1024.0);
            _output.WriteLine($"[MEMORY-PROFILE] Bounded (MaxCapacity=50K, 200K writes) | Retained Heap Delta: {boundedDeltaMb:F2} MB");
            boundedDeltaMb.Should().BeLessThan(64.0, "Bounded MaxCapacity cache must cap retained managed heap");
        }
    }
}
