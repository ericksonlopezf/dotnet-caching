// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

[Trait("Category", "Integration")]
public sealed partial class RedisTestcontainersIntegrationTests : IAsyncLifetime
{
    private readonly RedisContainer _container = new RedisBuilder("redis:7-alpine").Build();
    private IConnectionMultiplexer _multiplexer = null!;

    public sealed record ContainerCachePayload(int OrderId, string Tenant, decimal Total);

    [JsonSerializable(typeof(ContainerCachePayload))]
    [JsonSerializable(typeof(string))]
    private sealed partial class ContainerJsonContext : JsonSerializerContext
    {
    }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _multiplexer = await ConnectionMultiplexer.ConnectAsync(_container.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        if (_multiplexer is not null)
        {
            await _multiplexer.DisposeAsync();
        }

        await _container.DisposeAsync();
    }

    [Fact]
    public async Task RedisCacheProvider_AgainstLiveDockerRedis_SupportsSetGetStampedeTagsAndPrefixEviction()
    {
        var opts = Options.Create(new RedisCacheOptions
        {
            InstanceName = $"it:{Guid.NewGuid():N}",
            JsonSerializerContext = ContainerJsonContext.Default,
            DefaultAbsoluteExpiration = TimeSpan.FromMinutes(5)
        });

        await using var nodeA = new RedisCacheProvider(_multiplexer, opts, NullLogger<RedisCacheProvider>.Instance);
        await using var nodeB = new RedisCacheProvider(_multiplexer, opts, NullLogger<RedisCacheProvider>.Instance);

        // 1. Cross-node SetWithTags & Get
        var payload = new ContainerCachePayload(1001, "acme", 250.75m);
        var setRes = await nodeA.SetWithTagsAsync("order:1001", payload, ["tenant:acme", "orders"]);
        setRes.IsSuccess.Should().BeTrue();
        setRes.Value.Should().BeTrue();

        var getRes = await nodeB.GetAsync<ContainerCachePayload>("order:1001");
        getRes.IsSuccess.Should().BeTrue();
        getRes.Value.Should().Be(payload);

        // 2. Distributed stampede protection across two RedisCacheProvider instances
        var factoryCalls = 0;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callers = new List<Task<EricksonLopez.Result.Result<ContainerCachePayload>>>();
        for (var i = 0; i < 16; i++)
        {
            var provider = i % 2 == 0 ? nodeA : nodeB;
            callers.Add(Task.Run(async () =>
            {
                await barrier.Task;
                return await provider.GetOrCreateAsync(
                    "stampede:live",
                    async ct =>
                    {
                        Interlocked.Increment(ref factoryCalls);
                        await Task.Delay(30, ct);
                        return new ContainerCachePayload(2002, "acme", 99.99m);
                    },
                    CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(2)));
            }));
        }

        barrier.SetResult();
        var results = await Task.WhenAll(callers);
        factoryCalls.Should().Be(1);
        results.Should().OnlyContain(r => r.IsSuccess && r.Value.OrderId == 2002);

        // 3. Lua tag invalidation
        var tagRemoved = await nodeB.RemoveByTagAsync("orders");
        tagRemoved.IsSuccess.Should().BeTrue();
        tagRemoved.Value.Should().BeTrue();
        (await nodeA.ExistsAsync("order:1001")).Value.Should().BeFalse();

        // 4. Lua SCAN + UNLINK prefix invalidation
        await nodeA.SetAsync("batch:1", payload);
        await nodeA.SetAsync("batch:2", payload);
        var prefixRemoved = await nodeB.RemoveByPrefixAsync("batch:");
        prefixRemoved.IsSuccess.Should().BeTrue();
        (await nodeA.ExistsAsync("batch:1")).Value.Should().BeFalse();
        (await nodeA.ExistsAsync("batch:2")).Value.Should().BeFalse();
    }

    [Fact]
    public async Task MicrosoftHybridCacheWithRedisDistributedCache_AgainstLiveDockerRedis_IsolatesTenantsAndSharesL2()
    {
        var instancePrefix = $"hyb:{Guid.NewGuid():N}";

        var servicesNode1 = new ServiceCollection();
        servicesNode1.AddRedisDistributedCache(_multiplexer, opts => opts.InstanceName = instancePrefix);
        servicesNode1.AddMicrosoftHybridCache(jsonSerializerContext: ContainerJsonContext.Default);
        await using var sp1 = servicesNode1.BuildServiceProvider();

        var servicesNode2 = new ServiceCollection();
        servicesNode2.AddRedisDistributedCache(_multiplexer, opts => opts.InstanceName = instancePrefix);
        servicesNode2.AddMicrosoftHybridCache(jsonSerializerContext: ContainerJsonContext.Default);
        await using var sp2 = servicesNode2.BuildServiceProvider();

        var node1TenantA = new TenantPartitionedCacheProvider(sp1.GetRequiredService<MicrosoftHybridCacheProvider>(), () => "tenant-alpha");
        var node2TenantA = new TenantPartitionedCacheProvider(sp2.GetRequiredService<MicrosoftHybridCacheProvider>(), () => "tenant-alpha");
        var node2TenantB = new TenantPartitionedCacheProvider(sp2.GetRequiredService<MicrosoftHybridCacheProvider>(), () => "tenant-beta");

        var expected = new ContainerCachePayload(77, "tenant-alpha", 42.50m);
        await node1TenantA.SetWithTagsAsync(
            "invoice:77",
            expected,
            ["invoices"],
            HybridCacheEntryOptions.FromDurations(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5)));

        // Node 2 (cold L1) reads tenant-alpha from shared L2 Docker Redis
        var fromL2 = await node2TenantA.GetAsync<ContainerCachePayload>("invoice:77");
        fromL2.IsSuccess.Should().BeTrue();
        fromL2.Value.Should().Be(expected);

        // Tenant B cannot see tenant-alpha's key
        var crossTenant = await node2TenantB.GetAsync<ContainerCachePayload>("invoice:77");
        crossTenant.IsSuccess.Should().BeTrue();
        crossTenant.Value.Should().BeNull();

        // Tenant-scoped tag invalidation propagates through L2 Redis to both Node 1 and a fresh Node 3 (cold L1)
        await node1TenantA.RemoveByTagAsync("invoices");
        (await node1TenantA.GetAsync<ContainerCachePayload>("invoice:77")).Value.Should().BeNull();

        var servicesNode3 = new ServiceCollection();
        servicesNode3.AddRedisDistributedCache(_multiplexer, opts => opts.InstanceName = instancePrefix);
        servicesNode3.AddMicrosoftHybridCache(jsonSerializerContext: ContainerJsonContext.Default);
        await using var sp3 = servicesNode3.BuildServiceProvider();
        var node3TenantA = new TenantPartitionedCacheProvider(sp3.GetRequiredService<MicrosoftHybridCacheProvider>(), () => "tenant-alpha");
        (await node3TenantA.GetAsync<ContainerCachePayload>("invoice:77")).Value.Should().BeNull();
    }
}
