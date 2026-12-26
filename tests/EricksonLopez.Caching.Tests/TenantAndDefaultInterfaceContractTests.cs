// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Result;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Caching.Tests;

/// <summary>
/// Exhaustive contract, branch, DI-lifetime, and default-interface-method tests for
/// <see cref="TenantPartitionedCacheProvider"/>, <see cref="CachingServiceCollectionExtensions.AddTenantPartitionedCache"/>,
/// <see cref="ICacheProvider"/> default interface methods, and <see cref="ICacheInvalidator"/> default interface methods.
/// </summary>
public sealed class TenantAndDefaultInterfaceContractTests
{
    private sealed class MinimalUntaggedCacheProvider : ICacheProvider
    {
        private readonly ConcurrentDictionary<string, object?> _data = new(StringComparer.Ordinal);
        public bool ForceSetFailure { get; set; }

        public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (_data.TryGetValue(key, out var val) && val is T typed)
            {
                return Task.FromResult(Result<T?>.Success(typed));
            }

            return Task.FromResult(Result<T?>.Success(default));
        }

        public async Task<Result<T>> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            CacheEntryOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var existing = await GetAsync<T>(key, cancellationToken);
            if (existing.IsSuccess && existing.Value is not null)
            {
                return Result<T>.Success(existing.Value);
            }

            var created = await factory(cancellationToken);
            _data[key] = created;
            return Result<T>.Success(created);
        }

        public Task<Result<bool>> SetAsync<T>(
            string key,
            T value,
            CacheEntryOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (ForceSetFailure)
            {
                return Task.FromResult(Result<bool>.Success(false));
            }

            _data[key] = value;
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            return Task.FromResult(Result<bool>.Success(_data.TryRemove(key, out _)));
        }

        public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
            foreach (var k in _data.Keys)
            {
                if (k.StartsWith(prefix, StringComparison.Ordinal))
                {
                    _data.TryRemove(k, out _);
                }
            }

            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(key);
            return Task.FromResult(Result<bool>.Success(_data.ContainsKey(key)));
        }
    }

    private sealed class MinimalCustomInvalidator : ICacheInvalidator
    {
        private readonly HashSet<string> _evicted = new(StringComparer.Ordinal);

        public Task<Result<bool>> InvalidateAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(_evicted.Add(key)));
        public Task<Result<bool>> InvalidateByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));

        public Task<Result<bool>> InvalidateByPrefixesAsync(IEnumerable<string> prefixes, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));

        public Task<Result<bool>> InvalidateByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));

        public Task<Result<bool>> InvalidateByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Success(true));
    }

    [Fact]
    public async Task ICacheProvider_DefaultInterfaceMethods_ExecuteExpectedFallbackSemantics()
    {
        ICacheProvider minimal = new MinimalUntaggedCacheProvider();

        // Guard clauses on DIMs
        await Assert.ThrowsAsync<ArgumentNullException>(() => minimal.GetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => minimal.SetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => minimal.RemoveManyAsync(null!));

        // Default ExistsAsync, ExpireAsync, RefreshAsync return Success(false)
        (await minimal.ExistsAsync("k1")).Value.Should().BeFalse();
        (await minimal.ExpireAsync("k1", TimeSpan.FromMinutes(1))).Value.Should().BeFalse();
        (await minimal.RefreshAsync("k1")).Value.Should().BeFalse();

        // SetManyAsync success
        var setManyOk = await minimal.SetManyAsync([
            new KeyValuePair<string, string>("k1", "v1"),
            new KeyValuePair<string, string>("k2", "v2")
        ]);
        setManyOk.IsSuccess.Should().BeTrue();
        setManyOk.Value.Should().BeTrue();

        // GetManyAsync skips empty keys and returns hits
        var getMany = await minimal.GetManyAsync<string>(["k1", "", "missing", "k2"]);
        getMany.IsSuccess.Should().BeTrue();
        getMany.Value.Should().HaveCount(2);
        getMany.Value["k1"].Should().Be("v1");
        getMany.Value["k2"].Should().Be("v2");

        // RemoveManyAsync skips empty keys and counts removed entries
        var remMany = await minimal.RemoveManyAsync(["k1", "", "missing"]);
        remMany.IsSuccess.Should().BeTrue();
        remMany.Value.Should().Be(1);

        // SetManyAsync when underlying SetAsync returns false
        ((MinimalUntaggedCacheProvider)minimal).ForceSetFailure = true;
        var setManyFail = await minimal.SetManyAsync([new KeyValuePair<string, string>("k3", "v3")]);
        setManyFail.IsSuccess.Should().BeTrue();
        setManyFail.Value.Should().BeFalse();
    }

    [Fact]
    public async Task ICacheInvalidator_DefaultInterfaceMethods_ExecuteExpectedFallbackSemantics()
    {
        ICacheInvalidator invalidator = new MinimalCustomInvalidator();

        var invSingle = await invalidator.InvalidateAsync("any_key");
        invSingle.IsSuccess.Should().BeTrue();
        invSingle.Value.Should().BeTrue();

        var invMany = await invalidator.InvalidateManyAsync(["k1", "", "   ", "k2", "any_key"]);
        invMany.IsSuccess.Should().BeTrue();
        invMany.Value.Should().Be(2);
    }

    [Fact]
    public async Task TenantPartitionedCacheProvider_AllOperations_NullTenantFallback_HybridOptions_AndGuardClauses()
    {
        // Constructor guard clauses
        using var inner = new MemoryCacheProvider();
        Assert.Throws<ArgumentNullException>(() => new TenantPartitionedCacheProvider(null!, () => "t1"));
        Assert.Throws<ArgumentNullException>(() => new TenantPartitionedCacheProvider(inner, null!));

        string? currentTenant = null; // Null/whitespace tenant must fail closed
        var sut = new TenantPartitionedCacheProvider(inner, () => currentTenant);

        // Method guard clauses
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.GetAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.GetOrCreateAsync<string>(null!, _ => Task.FromResult("v")));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.GetOrCreateAsync<string>("k", null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.SetAsync<string>(null!, "v"));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.SetWithTagsAsync<string>(null!, "v", ["t"]));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.SetWithTagsAsync<string>("k", "v", null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.RemoveAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.RemoveByPrefixAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => sut.RemoveByPrefixAsync("   "));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.RemoveManyAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.GetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.SetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.ExpireAsync(null!, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.RefreshAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.ExistsAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.RemoveByTagAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => sut.RemoveByTagAsync("   "));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.RemoveByTagsAsync(null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SetAsync("hk", "hv"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ClearCurrentTenantAsync());

        // Explicit tenant partitioning + HybridCacheEntryOptions tag partitioning
        currentTenant = "org-primary";
        var hybridOpts = new HybridCacheEntryOptions
        {
            LocalCacheDuration = TimeSpan.FromMinutes(5),
            DistributedCacheDuration = TimeSpan.FromMinutes(15),
            Tags = ["h_tag"]
        };
        (await sut.SetAsync("hk", "hv", hybridOpts)).Value.Should().BeTrue();
        (await inner.ExistsAsync("tenant:org-primary:hk")).Value.Should().BeTrue();
        (await sut.ExistsAsync("hk")).Value.Should().BeTrue();
        (await sut.RefreshAsync("hk")).Value.Should().BeTrue();
        (await sut.ExpireAsync("hk", TimeSpan.FromMinutes(10))).Value.Should().BeTrue();

        // RemoveByTagAsync on tenant evicts HybridCacheEntryOptions-tagged entry
        (await sut.RemoveByTagAsync("h_tag")).Value.Should().BeTrue();
        (await sut.ExistsAsync("hk")).Value.Should().BeFalse();

        // Named tenant GetOrCreateAsync, RemoveAsync, RemoveByPrefixAsync, GetManyAsync, SetManyAsync, RemoveByTagsAsync
        currentTenant = "tenant:acme";
        var goc = await sut.GetOrCreateAsync("goc_k", _ => Task.FromResult("goc_v"), new CacheEntryOptions { Tags = ["t_goc"] });
        goc.Value.Should().Be("goc_v");
        (await sut.RemoveAsync("goc_k")).Value.Should().BeTrue();

        await sut.SetManyAsync([
            new KeyValuePair<string, string>("p:1", "one"),
            new KeyValuePair<string, string>("p:2", "two")
        ]);
        var batch = await sut.GetManyAsync<string>(["p:1", "", "p:2"]);
        batch.Value.Should().HaveCount(2);
        (await sut.RemoveByPrefixAsync("p:")).Value.Should().BeTrue();
        (await sut.GetAsync<string>("p:1")).Value.Should().BeNull();

        await sut.SetWithTagsAsync("tw:1", "val1", ["tag1", "tag2"]);
        (await sut.RemoveByTagsAsync(["tag1", "tag2"])).Value.Should().BeTrue();
        (await sut.GetAsync<string>("tw:1")).Value.Should().BeNull();
    }

    [Fact]
    public async Task TenantPartitionedCacheProvider_UntaggedInnerProvider_And_InnerGetManyFailure_HandledGracefully()
    {
        var untaggedInner = Substitute.For<ICacheProvider>();
        untaggedInner.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Success(true));
        untaggedInner.GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyDictionary<string, string>>.Failure(new Error("Cache.BackendDown", "Down")));

        var sut = new TenantPartitionedCacheProvider(untaggedInner, () => "t_untagged");

        // SetWithTagsAsync falls back to SetAsync when inner provider does not implement ITaggedCacheProvider
        var setRes = await sut.SetWithTagsAsync("k1", "v1", ["tagA"]);
        setRes.IsSuccess.Should().BeTrue();

        // RemoveByTagAsync & RemoveByTagsAsync return Cache.TagsNotSupported
        var remTag = await sut.RemoveByTagAsync("tagA");
        remTag.IsFailure.Should().BeTrue();
        remTag.Error.Code.Should().Be("Cache.TagsNotSupported");

        var remTags = await sut.RemoveByTagsAsync(["tagA"]);
        remTags.IsFailure.Should().BeTrue();
        remTags.Error.Code.Should().Be("Cache.TagsNotSupported");

        // GetManyAsync forwards inner failure result
        var manyFail = await sut.GetManyAsync<string>(["k1"]);
        manyFail.IsFailure.Should().BeTrue();
        manyFail.Error.Code.Should().Be("Cache.BackendDown");
    }

    [Fact]
    public async Task AddTenantPartitionedCache_PreservesSingletonBackendAcrossScopes_ForFactoryInstanceTypeAndFallbackRegistrations()
    {
        // Guard clauses
        IServiceCollection nullServices = null!;
        Assert.Throws<ArgumentNullException>(() => nullServices.AddTenantPartitionedCache(_ => "t1"));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddTenantPartitionedCache(null!));

        // 1. Decorating Type-based Singleton registration (AddSingleton<ICacheProvider, MinimalUntaggedCacheProvider>)
        // Must share the SINGLETON cache state across distinct DI scopes!
        var currentTenant = "alpha";
        var scType = new ServiceCollection();
        scType.AddSingleton<ICacheProvider, MinimalUntaggedCacheProvider>();
        scType.AddTenantPartitionedCache(_ => currentTenant);
        await using (var sp = scType.BuildServiceProvider())
        {
            using (var scope1 = sp.CreateScope())
            {
                var c1 = scope1.ServiceProvider.GetRequiredService<ICacheProvider>();
                await c1.SetAsync("shared_k", "alpha_secret");
            }

            using (var scope2 = sp.CreateScope())
            {
                var c2 = scope2.ServiceProvider.GetRequiredService<ICacheProvider>();
                (await c2.GetAsync<string>("shared_k")).Value.Should().Be("alpha_secret",
                    "Singleton inner cache state must survive across DI scopes");

                currentTenant = "beta";
                (await c2.GetAsync<string>("shared_k")).Value.Should().BeNull(
                    "Tenant beta must remain isolated from tenant alpha");
            }
        }

        // 2. Decorating Instance-based registration
        using var explicitInstance = new MemoryCacheProvider();
        var scInstance = new ServiceCollection();
        scInstance.AddSingleton<ICacheProvider>(explicitInstance);
        scInstance.AddTenantPartitionedCache(_ => "inst_tenant");
        await using (var sp = scInstance.BuildServiceProvider())
        {
            using var scope = sp.CreateScope();
            var tagged = scope.ServiceProvider.GetRequiredService<ITaggedCacheProvider>();
            await tagged.SetAsync("ik", "iv");
            (await explicitInstance.GetAsync<string>("tenant:inst_tenant:ik")).Value.Should().Be("iv");
        }

        // 3. Decorating Factory-based registration (AddMemoryCacheProvider)
        var scFactory = new ServiceCollection();
        scFactory.AddMemoryCacheProvider();
        scFactory.AddTenantPartitionedCache(_ => "fac_tenant");
        await using (var sp = scFactory.BuildServiceProvider())
        {
            using var scope = sp.CreateScope();
            var cache = scope.ServiceProvider.GetRequiredService<ICacheProvider>();
            (await cache.SetAsync("fk", "fv")).Value.Should().BeTrue();
            (await cache.GetAsync<string>("fk")).Value.Should().Be("fv");
        }

        // 4. Fallback when only concrete MemoryCacheProvider is registered
        var scFallback = new ServiceCollection();
        scFallback.AddSingleton<MemoryCacheProvider>();
        scFallback.AddTenantPartitionedCache(_ => "fb_tenant");
        await using (var sp = scFallback.BuildServiceProvider())
        {
            using var scope = sp.CreateScope();
            var cache = scope.ServiceProvider.GetRequiredService<ICacheProvider>();
            (await cache.SetAsync("fbk", "fbv")).Value.Should().BeTrue();
            (await cache.GetAsync<string>("fbk")).Value.Should().Be("fbv");
        }
    }

    [Fact]
    public async Task HybridCacheProvider_BulkOperations_L2OnlyExpireRefresh_And_FailClosedRemoval()
    {
        using var l1 = new MemoryCacheProvider();
        using var l2 = new MemoryCacheProvider();
        var hybrid = new HybridCacheProvider(l1, l2);

        // Guard clauses on bulk & TTL methods
        await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.GetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.SetManyAsync<string>(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.RemoveManyAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.ExpireAsync(null!, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.RefreshAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => hybrid.ExistsAsync(null!));

        // SetManyAsync with tiered durations (short L1, longer L2)
        var setMany = await hybrid.SetManyAsync([
            new KeyValuePair<string, string>("b1", "v1"),
            new KeyValuePair<string, string>("b2", "v2")
        ], HybridCacheEntryOptions.FromDurations(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30)));
        setMany.IsSuccess.Should().BeTrue();
        setMany.Value.Should().BeTrue();

        // GetManyAsync when all keys hit L1
        var allL1 = await hybrid.GetManyAsync<string>(["b1", "", "b2"]);
        allL1.Value.Should().HaveCount(2);

        // Simulate L1 eviction of b2 while b2 remains in L2
        await l1.RemoveAsync("b2");

        // L2-only ExpireAsync and RefreshAsync must report true because b2 exists in L2!
        (await hybrid.RefreshAsync("b2")).Value.Should().BeTrue();
        (await hybrid.ExpireAsync("b2", TimeSpan.FromMinutes(20))).Value.Should().BeTrue();
        (await hybrid.ExpireAsync("missing_everywhere", TimeSpan.FromMinutes(20))).Value.Should().BeFalse();
        (await hybrid.RefreshAsync("missing_everywhere")).Value.Should().BeFalse();
        (await hybrid.ExpireAsync("b2", TimeSpan.Zero)).IsFailure.Should().BeTrue();

        // GetManyAsync promotes b2 from L2 back into L1
        var mixed = await hybrid.GetManyAsync<string>(["b1", "b2", "missing"]);
        mixed.Value.Should().HaveCount(2);
        (await l1.GetAsync<string>("b2")).Value.Should().Be("v2");

        // RemoveManyAsync removes from both tiers and returns count
        var removed = await hybrid.RemoveManyAsync(["b1", "b2", "missing"]);
        removed.Value.Should().Be(2);
        (await hybrid.ExistsAsync("b1")).Value.Should().BeFalse();

        // Fail-closed removal mode (failOpenOnRemoval: false) propagates L2 removal errors while still evicting L1
        var failingL2 = Substitute.For<ITaggedCacheProvider>();
        failingL2.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.RemoveByPrefixAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.RemoveManyAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<long>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.RemoveByTagAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.GetManyAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<IReadOnlyDictionary<string, string>>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.SetManyAsync(Arg.Any<IEnumerable<KeyValuePair<string, string>>>(), Arg.Any<CacheEntryOptions?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.ExpireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.RefreshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 down"));
        failingL2.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("L2 down"));

        var failClosedHybrid = new HybridCacheProvider(l1, failingL2, failOpenOnRemoval: false);
        (await failClosedHybrid.SetManyAsync([new KeyValuePair<string, string>("fc:1", "val")])).Value.Should().BeTrue();
        (await failClosedHybrid.GetManyAsync<string>(["fc:1", "fc:missing"])).Value.Should().ContainKey("fc:1");
        (await failClosedHybrid.ExpireAsync("fc:1", TimeSpan.FromMinutes(5))).Value.Should().BeTrue();
        (await failClosedHybrid.RefreshAsync("fc:1")).Value.Should().BeTrue();
        (await failClosedHybrid.ExistsAsync("fc:missing")).Value.Should().BeFalse();

        (await failClosedHybrid.RemoveAsync("fc:1")).IsFailure.Should().BeTrue();
        (await l1.ExistsAsync("fc:1")).Value.Should().BeFalse("L1 must still be evicted even when fail-closed L2 fails");
        (await failClosedHybrid.RemoveByPrefixAsync("fc:")).IsFailure.Should().BeTrue();
        (await failClosedHybrid.RemoveManyAsync(["fc:1"])).IsFailure.Should().BeTrue();
        (await failClosedHybrid.RemoveByTagAsync("tag_fc")).IsFailure.Should().BeTrue();
        (await failClosedHybrid.RemoveByTagsAsync(["tag_fc"])).Value.Should().BeFalse();
    }
}
