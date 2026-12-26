// Copyright © Erickson Lopez. MIT License.
using System;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using EricksonLopez.Caching.Redis;
using Xunit;

namespace EricksonLopez.Caching.Redis.Tests;

public sealed class ArchitectureRulesTests
{
    private static readonly Assembly RedisAssembly = typeof(RedisCacheProvider).Assembly;

    [Fact]
    public void RedisCacheProvider_ShouldImplement_ITaggedCacheProviderAndIAsyncDisposable()
    {
        var matchingTypes = RedisAssembly.GetTypes()
            .Where(t => string.Equals(t.Name, "RedisCacheProvider", StringComparison.Ordinal))
            .ToList();

        matchingTypes.Should().NotBeEmpty();

        var nonCompliant = matchingTypes
            .Where(t => !typeof(ITaggedCacheProvider).IsAssignableFrom(t) || !typeof(IAsyncDisposable).IsAssignableFrom(t))
            .Select(t => t.FullName ?? t.Name)
            .ToList();

        nonCompliant.Should().BeEmpty();
    }

    [Fact]
    public void RedisClasses_InRedisAssembly_ShouldBeSealed()
    {
        var types = RedisAssembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && !t.IsSealed && !t.Name.StartsWith('<'))
            .ToList();

        types.Should().BeEmpty();
    }

    [Fact]
    public void PublicTypes_ShouldResideIn_RedisNamespace()
    {
        var publicTypes = RedisAssembly.GetTypes()
            .Where(t => t.IsPublic || t.IsNestedPublic)
            .ToList();

        publicTypes.Should().NotBeEmpty();

        var violations = publicTypes
            .Where(t => t.Namespace is null ||
                        (!string.Equals(t.Namespace, "EricksonLopez.Caching.Redis", StringComparison.Ordinal) &&
                         !t.Namespace.StartsWith("EricksonLopez.Caching.Redis.", StringComparison.Ordinal)))
            .Select(t => t.FullName ?? t.Name)
            .ToList();

        violations.Should().BeEmpty();
    }
}
