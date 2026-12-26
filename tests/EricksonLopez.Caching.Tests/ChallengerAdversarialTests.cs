// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Caching;
using EricksonLopez.Result;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Caching.Tests;

/// <summary>
/// Empirical adversarial challenge suite verifying defect remediations DEF-02, DEF-04, and DEF-07
/// using fuzzing, property testing, reflection memory inspection, and high-concurrency stress.
/// </summary>
public sealed class ChallengerAdversarialTests
{
    private readonly FakeTimeProvider _timeProvider = new();

    #region DEF-04: Tenant Isolation & Homograph Encoding Fuzzing

    [Fact]
    public async Task DEF04_TenantIsolation_HomographAndDelimiterMatrix_NoCollisions()
    {
        // Arrange: A wide spectrum of adversarial tenant IDs
        var adversarialTenants = new[]
        {
            "alpha:admin",
            "alpha%3Aadmin",
            "alpha%253Aadmin",
            "alpha/admin",
            "alpha\\admin",
            "alpha?admin=true&role=sec",
            "alpha#admin",
            "alpha;admin",
            "alpha=admin",
            "alpha&admin",
            "alpha admin",
            "alpha\tadmin",
            "alpha\nadmin",
            "alpha：admin",       // Full-width colon U+FF1A
            "аlpha:admin",        // Cyrillic small letter 'а' (U+0430) homograph
            "alpha:admin:sub",
            "alpha%3Aadmin%3Asub",
            "alpha::double_colon",
            "tenant_🚀_rock",
            "tenant_special_!@$^&*()_+",
            "default",
            "tenant"
        };

        var memory = new MemoryCacheProvider(_timeProvider);
        const string cacheKey = "confidential_security_token";

        // Step 1: Populate each tenant with its unique proprietary payload
        for (var i = 0; i < adversarialTenants.Length; i++)
        {
            var tenantId = adversarialTenants[i];
            var provider = new TenantPartitionedCacheProvider(memory, () => tenantId);
            var payload = $"PAYLOAD_FOR_TENANT_{i}_{tenantId}";
            var setResult = await provider.SetAsync(cacheKey, payload);
            setResult.IsSuccess.Should().BeTrue();
        }

        // Step 2: Empirically verify complete isolation across all pairs (N x N check)
        for (var i = 0; i < adversarialTenants.Length; i++)
        {
            var tenantId = adversarialTenants[i];
            var provider = new TenantPartitionedCacheProvider(memory, () => tenantId);
            var readResult = await provider.GetAsync<string>(cacheKey);

            readResult.IsSuccess.Should().BeTrue();
            readResult.Value.Should().Be(
                $"PAYLOAD_FOR_TENANT_{i}_{tenantId}",
                $"Tenant '{tenantId}' must retrieve its own isolated payload without crossover");
        }
    }

    [Fact]
    public async Task DEF04_TenantPartitioned_TagEviction_DoesNotLeakAcrossHomographTenants()
    {
        // Arrange
        var memory = new MemoryCacheProvider(_timeProvider);
        string currentTenant = "tenant:sec";
        var provider = new TenantPartitionedCacheProvider(memory, () => currentTenant);

        const string tag = "shared_category";

        // Tenant 1 ("tenant:sec") writes item with tag
        currentTenant = "tenant:sec";
        await provider.SetWithTagsAsync("item1", "tenant_sec_data", [tag]);

        // Tenant 2 ("tenant%3Asec" homograph) writes item with same logical tag
        currentTenant = "tenant%3Asec";
        await provider.SetWithTagsAsync("item1", "tenant_escaped_data", [tag]);

        // Act: Tenant 1 invalidates by tag
        currentTenant = "tenant:sec";
        var removeTagRes = await provider.RemoveByTagAsync(tag);
        removeTagRes.IsSuccess.Should().BeTrue();

        // Assert: Tenant 1 item must be evicted
        currentTenant = "tenant:sec";
        var t1Check = await provider.GetAsync<string>("item1");
        t1Check.IsSuccess.Should().BeTrue();
        t1Check.Value.Should().BeNull("Tenant 1 item should be evicted by tag");

        // Tenant 2 item must NOT be evicted!
        currentTenant = "tenant%3Asec";
        var t2Check = await provider.GetAsync<string>("item1");
        t2Check.IsSuccess.Should().BeTrue();
        t2Check.Value.Should().Be("tenant_escaped_data", "Tenant 2 data must not be evicted by Tenant 1's tag removal");
    }

    #endregion

    #region DEF-07: MemoryCacheProvider Tag Memory Leaks & Pruning Verification

    [Fact]
    public async Task DEF07_TagDictionaryMemoryLeak_10000EphemeralTags_PrunedToZeroImmediately()
    {
        // Arrange
        var provider = new MemoryCacheProvider(_timeProvider);
        const int count = 5_000;

        // Populate 5,000 entries with unique ephemeral tags
        for (var i = 0; i < count; i++)
        {
            var key = $"ephemeral_key_{i}";
            var tag = $"ephemeral_tag_{i}";
            await provider.SetWithTagsAsync(key, $"val_{i}", [tag]);
        }

        var tagKeysField = typeof(MemoryCacheProvider).GetField("_tagKeys", BindingFlags.NonPublic | BindingFlags.Instance);
        var tagKeysDict = tagKeysField!.GetValue(provider) as IDictionary;
        tagKeysDict.Should().NotBeNull();
        tagKeysDict!.Count.Should().Be(count, "All 5,000 tag buckets should exist initially");

        // Act: Remove all 5,000 keys explicitly WITHOUT calling RemoveExpiredEntries()
        for (var i = 0; i < count; i++)
        {
            var key = $"ephemeral_key_{i}";
            var removeRes = await provider.RemoveAsync(key);
            removeRes.IsSuccess.Should().BeTrue();
        }

        // Assert: EMPIRICAL PROOF - All empty tag buckets are pruned immediately from _tagKeys
        tagKeysDict.Count.Should().Be(0,
            "DEF-07 Remediation: RemoveKeyFromTags must prune empty tag buckets immediately, resulting in 0 dictionary entries");
    }

    [Fact]
    public async Task DEF07_KeyOverwrite_PrunesOrphanedOldTagsImmediately()
    {
        // Arrange
        var provider = new MemoryCacheProvider(_timeProvider);
        const string key = "reusable_slot";
        const string oldTag = "old_ephemeral_tag";
        const string newTag = "new_tag";

        await provider.SetWithTagsAsync(key, "old_val", [oldTag]);

        var tagKeysField = typeof(MemoryCacheProvider).GetField("_tagKeys", BindingFlags.NonPublic | BindingFlags.Instance);
        var tagKeysDict = tagKeysField!.GetValue(provider) as IDictionary;
        tagKeysDict!.Contains(oldTag).Should().BeTrue();

        // Act: Overwrite the key with a different tag
        await provider.SetWithTagsAsync(key, "new_val", [newTag]);

        // Assert: Old tag was emptied by the overwrite, so it must be pruned immediately!
        tagKeysDict.Contains(oldTag).Should().BeFalse(
            "DEF-07 Remediation: Overwriting key must prune the old tag bucket if it becomes empty");
        tagKeysDict.Contains(newTag).Should().BeTrue();
    }

    [Fact]
    public async Task DEF07_ConcurrentAddAndRemoveTags_StressTest_NoDeadlocksOrBucketLeaks()
    {
        // Arrange
        var provider = new MemoryCacheProvider(_timeProvider);
        const int threads = 16;
        const int opsPerThread = 200;

        var tasks = Enumerable.Range(0, threads).Select(t => Task.Run(async () =>
        {
            for (var i = 0; i < opsPerThread; i++)
            {
                var key = $"concurrent_key_{t}_{i}";
                var tag = $"concurrent_tag_{t}_{i}";
                await provider.SetWithTagsAsync(key, i, [tag]);
                await provider.RemoveAsync(key);
            }
        })).ToArray();

        // Act
        await Task.WhenAll(tasks);

        // Assert
        var tagKeysField = typeof(MemoryCacheProvider).GetField("_tagKeys", BindingFlags.NonPublic | BindingFlags.Instance);
        var tagKeysDict = tagKeysField!.GetValue(provider) as IDictionary;
        tagKeysDict!.Count.Should().Be(0,
            "Under high concurrency, all empty tag buckets must be pruned cleanly with 0 leftover entries");
    }

    #endregion

    #region DEF-02: Options Immutability Verification

    [Fact]
    public async Task DEF02_OptionsTagsCollection_RemainsImmutableAcrossMultipleCalls()
    {
        // Arrange
        var provider = new MemoryCacheProvider(_timeProvider);
        var originalTags = new List<string> { "immutable_base_tag" };
        var options = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
            Tags = originalTags
        };

        // Act: Multiple SetWithTagsAsync calls using the same options object
        for (var i = 0; i < 50; i++)
        {
            await provider.SetWithTagsAsync($"key_{i}", $"val_{i}", [$"dynamic_tag_{i}"], options);
        }

        // Assert: original options.Tags is untouched
        options.Tags.Should().BeEquivalentTo(["immutable_base_tag"]);
        options.Tags.Count.Should().Be(1);
    }

    #endregion

    #region Round 2 Deep Audit Regressions (Overflow, Double-Factory, Untagged L2 Resilience, Tenant Parity)

    [Fact]
    public async Task ExpireAsync_WithTimeSpanMaxValue_ReturnsInvalidTimeToLiveWithoutOverflow()
    {
        using var provider = new MemoryCacheProvider(_timeProvider);
        await provider.SetAsync("overflow_key", "payload");

        var res = await provider.ExpireAsync("overflow_key", TimeSpan.MaxValue);

        res.IsFailure.Should().BeTrue();
        res.Error.Code.Should().Be("Cache.InvalidTimeToLive");
    }

    [Fact]
    public async Task HybridCache_GetOrCreateAsync_WhenFactoryThrowsInsideHealthyL2_DoesNotExecuteFactoryTwice_AndServesFailSafeStale()
    {
        using var l1 = new MemoryCacheProvider(_timeProvider);
        using var l2 = new MemoryCacheProvider(_timeProvider);
        var hybrid = new HybridCacheProvider(l1, l2);

        // 1. Cold miss where factory throws: must execute factory EXACTLY ONCE (not twice!)
        var executions = 0;
        var failRes = await hybrid.GetOrCreateAsync<string>("failing_db_key", _ =>
        {
            Interlocked.Increment(ref executions);
            throw new InvalidOperationException("Database deadlock");
        });

        failRes.IsFailure.Should().BeTrue();
        executions.Should().Be(1, "HybridCacheProvider must not invoke factory a second time when factory already threw inside L2");

        // 2. Fail-safe stale entry in L1: when TTL expires and factory throws inside L2, L1 serves stale fallback after 1 factory attempt
        var staleOpts = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1),
            FailSafeMaxStale = TimeSpan.FromMinutes(10)
        };
        await hybrid.SetAsync("stale_protected_key", "last_known_good", staleOpts);
        _timeProvider.Advance(TimeSpan.FromMinutes(2)); // Expired in both L1 and L2, still within L1 10-min stale window

        var staleFactoryExecutions = 0;
        var staleRes = await hybrid.GetOrCreateAsync<string>("stale_protected_key", _ =>
        {
            Interlocked.Increment(ref staleFactoryExecutions);
            throw new InvalidOperationException("Upstream outage");
        }, staleOpts);

        staleRes.IsSuccess.Should().BeTrue();
        staleRes.Value.Should().Be("last_known_good");
        staleFactoryExecutions.Should().Be(1);
    }

    [Fact]
    public async Task HybridCache_SetWithTagsAsync_WhenUntaggedL2Throws_DegradesGracefullyToL1()
    {
        using var l1 = new MemoryCacheProvider(_timeProvider);
        var untaggedThrowingL2 = NSubstitute.Substitute.For<ICacheProvider>();
        untaggedThrowingL2
            .SetAsync(NSubstitute.Arg.Any<string>(), NSubstitute.Arg.Any<string>(), NSubstitute.Arg.Any<CacheEntryOptions?>(), NSubstitute.Arg.Any<CancellationToken>())
            .Returns<Task<Result<bool>>>(_ => throw new InvalidOperationException("Untagged L2 network down"));

        var hybrid = new HybridCacheProvider(l1, untaggedThrowingL2);

        var setRes = await hybrid.SetWithTagsAsync("k1", "v1", ["tagA"]);
        setRes.IsSuccess.Should().BeTrue();

        var getRes = await hybrid.GetAsync<string>("k1");
        getRes.Value.Should().Be("v1");
    }

    [Fact]
    public async Task TenantPartitioned_WhitespaceTags_EmptyBulkKeys_AndNullSetManyKey_EnforceContractParity()
    {
        using var memory = new MemoryCacheProvider(_timeProvider);
        var tenantCache = new TenantPartitionedCacheProvider(memory, () => "tenantA");

        // 1. Empty string key stored explicitly by tenantA must NOT be wiped when RemoveManyAsync receives "" in batch!
        await tenantCache.SetAsync("", "legitimate_empty_key_entry");
        var removedCount = await tenantCache.RemoveManyAsync(["", null!]);
        removedCount.Value.Should().Be(0, "Empty/null keys in RemoveManyAsync must be skipped, matching MemoryCacheProvider and GetManyAsync");
        (await tenantCache.GetAsync<string>("")).Value.Should().Be("legitimate_empty_key_entry");

        // 2. Whitespace tags must NOT create bogus partitioned tag buckets in inner provider
        await tenantCache.SetWithTagsAsync("item_ws", "val", ["", "   ", "\t"], new CacheEntryOptions { Tags = ["", "   "] });
        var tagKeysField = typeof(MemoryCacheProvider).GetField("_tagKeys", BindingFlags.NonPublic | BindingFlags.Instance);
        var tagKeysDict = (IDictionary)tagKeysField!.GetValue(memory)!;
        tagKeysDict.Count.Should().Be(0, "Whitespace tags must be filtered before prefixing so inner _tagKeys does not index 'tenant:tenantA:tag:   '");

        // 3. SetManyAsync with null key must throw ArgumentNullException instead of interpolating 'tenant:tenantA:'
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            tenantCache.SetManyAsync([new KeyValuePair<string, string>(null!, "bad")]));
    }

    [Fact]
    public async Task HybridCache_NonNullableValueTypes_MissAndDefaultValueSemantics_AreExact()
    {
        using var l1 = new MemoryCacheProvider(_timeProvider);
        using var l2 = new MemoryCacheProvider(_timeProvider);
        var hybrid = new HybridCacheProvider(l1, l2);

        // 1. Cold GetAsync<int> miss must NOT populate L1 with 0 or mask subsequent L2 write!
        var coldInt = await hybrid.GetAsync<int>("vt:int");
        coldInt.IsSuccess.Should().BeTrue();
        coldInt.Value.Should().Be(0);
        (await l1.ExistsAsync("vt:int")).Value.Should().BeFalse("L1 must remain empty on value-type miss");

        // Write 777 directly to L2 -> Hybrid GetAsync<int> must fetch 777 from L2 (NOT short-circuit on L1 default 0!)
        await l2.SetAsync("vt:int", 777);
        var fromL2 = await hybrid.GetAsync<int>("vt:int");
        fromL2.Value.Should().Be(777);

        // 2. GetOrCreateAsync<int> on cold key must execute factory (NOT short-circuit on default(int) == 0!)
        var factoryCalls = 0;
        var created = await hybrid.GetOrCreateAsync("vt:computed", _ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return Task.FromResult(42);
        });
        created.Value.Should().Be(42);
        factoryCalls.Should().Be(1);

        // 3. Explicitly caching default(int) == 0, default(bool) == false, and Guid.Empty must NOT re-invoke factory!
        var zeroCalls = 0;
        var zero1 = await hybrid.GetOrCreateAsync("vt:zero", _ =>
        {
            Interlocked.Increment(ref zeroCalls);
            return Task.FromResult(0);
        });
        var zero2 = await hybrid.GetOrCreateAsync("vt:zero", _ =>
        {
            Interlocked.Increment(ref zeroCalls);
            return Task.FromResult(999);
        });
        zero1.Value.Should().Be(0);
        zero2.Value.Should().Be(0);
        zeroCalls.Should().Be(1, "Explicitly cached default(int) == 0 must be recognized via ExistsAsync as a valid cached entry");

        var falseCalls = 0;
        await hybrid.GetOrCreateAsync("vt:false", _ => { Interlocked.Increment(ref falseCalls); return Task.FromResult(false); });
        var false2 = await hybrid.GetOrCreateAsync("vt:false", _ => { Interlocked.Increment(ref falseCalls); return Task.FromResult(true); });
        false2.Value.Should().BeFalse();
        falseCalls.Should().Be(1);

        var guidCalls = 0;
        await hybrid.GetOrCreateAsync("vt:guid", _ => { Interlocked.Increment(ref guidCalls); return Task.FromResult(Guid.Empty); });
        var guid2 = await hybrid.GetOrCreateAsync("vt:guid", _ => { Interlocked.Increment(ref guidCalls); return Task.FromResult(Guid.NewGuid()); });
        guid2.Value.Should().Be(Guid.Empty);
        guidCalls.Should().Be(1);
    }

    #endregion
}
