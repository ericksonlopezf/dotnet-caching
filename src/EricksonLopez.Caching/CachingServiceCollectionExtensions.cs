// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EricksonLopez.Caching;

/// <summary>
/// Provides extension methods for configuring caching providers and services in Microsoft Dependency Injection.
/// </summary>
public static class CachingServiceCollectionExtensions
{
    private sealed class TenantResolverMarker(Func<IServiceProvider, string?> resolver)
    {
        public Func<IServiceProvider, string?> Resolver { get; } = resolver;
    }

    /// <summary>
    /// Registers the <see cref="MemoryCacheProvider"/> as the default singleton <see cref="ICacheProvider"/>
    /// and <see cref="ITaggedCacheProvider"/> using <c>TryAddSingleton</c>.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddMemoryCacheProvider(this IServiceCollection services) =>
        AddMemoryCacheProvider(services, null);

    /// <summary>
    /// Registers the <see cref="MemoryCacheProvider"/> as the default singleton <see cref="ICacheProvider"/>
    /// and <see cref="ITaggedCacheProvider"/> with optional custom configuration options using <c>TryAddSingleton</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional configuration action for <see cref="MemoryCacheOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddMemoryCacheProvider(
        this IServiceCollection services,
        Action<MemoryCacheOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddSingleton<MemoryCacheProvider>();
        services.TryAddSingleton<ICacheProvider>(sp => sp.GetRequiredService<MemoryCacheProvider>());
        services.TryAddSingleton<ITaggedCacheProvider>(sp => sp.GetRequiredService<MemoryCacheProvider>());
        return services;
    }

    /// <summary>
    /// Registers the canonical <see cref="CacheInvalidator"/> as the default scoped <see cref="ICacheInvalidator"/>
    /// using <c>TryAddScoped</c>.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddCacheInvalidator(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<ICacheInvalidator, CacheInvalidator>();
        return services;
    }

    /// <summary>
    /// Registers a custom implementation of <see cref="ICacheInvalidator"/> as a scoped service
    /// using <c>TryAddScoped</c>.
    /// </summary>
    /// <typeparam name="TInvalidator">The invalidator implementation type.</typeparam>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddCacheInvalidator<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TInvalidator>(this IServiceCollection services)
        where TInvalidator : class, ICacheInvalidator
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<ICacheInvalidator, TInvalidator>();
        return services;
    }

    /// <summary>
    /// Registers a singleton <see cref="HybridCacheProvider"/> that coordinates an L1 local cache with an L2 distributed cache.
    /// If <see cref="AddTenantPartitionedCache"/> was previously configured on the service collection, tenant partitioning
    /// is automatically preserved around the newly registered hybrid provider.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="localCacheFactory">Factory to resolve the L1 local in-memory cache.</param>
    /// <param name="distributedCacheFactory">Factory to resolve the L2 distributed cache.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/>, <paramref name="localCacheFactory"/>, or <paramref name="distributedCacheFactory"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddHybridCache(
        this IServiceCollection services,
        Func<IServiceProvider, ICacheProvider> localCacheFactory,
        Func<IServiceProvider, ICacheProvider> distributedCacheFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(localCacheFactory);
        ArgumentNullException.ThrowIfNull(distributedCacheFactory);

        services.AddSingleton<ICacheProvider>(sp =>
        {
            var local = localCacheFactory(sp);
            var distributed = distributedCacheFactory(sp);
            return new HybridCacheProvider(local, distributed);
        });

        services.AddSingleton<ITaggedCacheProvider>(sp =>
            (ITaggedCacheProvider)sp.GetRequiredService<ICacheProvider>());

        ReapplyTenantPartitionIfConfigured(services);
        return services;
    }

    /// <summary>
    /// Registers Microsoft's <see cref="HybridCache"/> together with <see cref="MicrosoftHybridCacheProvider"/>
    /// as the singleton <see cref="ICacheProvider"/> and <see cref="ITaggedCacheProvider"/> implementation.
    /// When a <see cref="JsonSerializerContext"/> is supplied, registers <see cref="SystemTextJsonHybridCacheSerializerFactory"/>
    /// for reflection-free Native AOT serialization. Automatically preserves any prior <see cref="AddTenantPartitionedCache"/>
    /// tenant isolation decorator.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Optional configuration delegate for <see cref="Microsoft.Extensions.Caching.Hybrid.HybridCacheOptions"/>.</param>
    /// <param name="jsonSerializerContext">Optional source-generated <see cref="JsonSerializerContext"/> for Native AOT serialization.</param>
    /// <returns>An <see cref="IHybridCacheBuilder"/> for registering additional serializers or factories.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IHybridCacheBuilder AddMicrosoftHybridCache(
        this IServiceCollection services,
        Action<Microsoft.Extensions.Caching.Hybrid.HybridCacheOptions>? configure = null,
        JsonSerializerContext? jsonSerializerContext = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var builder = configure is not null
            ? services.AddHybridCache(configure)
            : services.AddHybridCache();

        if (jsonSerializerContext is not null)
        {
            builder.AddSerializerFactory(new SystemTextJsonHybridCacheSerializerFactory(jsonSerializerContext));
        }

        services.AddSingleton<MicrosoftHybridCacheProvider>(sp => new MicrosoftHybridCacheProvider(
            sp.GetRequiredService<HybridCache>(),
            sp.GetService<IMemoryCache>(),
            sp.GetService<IDistributedCache>(),
            sp.GetService<TimeProvider>()));

        services.AddSingleton<ICacheProvider>(sp => sp.GetRequiredService<MicrosoftHybridCacheProvider>());
        services.AddSingleton<ITaggedCacheProvider>(sp => sp.GetRequiredService<MicrosoftHybridCacheProvider>());

        ReapplyTenantPartitionIfConfigured(services);
        return builder;
    }

    /// <summary>
    /// Decorates an existing <see cref="ICacheProvider"/> registration with <see cref="TenantPartitionedCacheProvider"/>
    /// using the specified tenant resolution delegate while preserving the inner registration lifetime.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="tenantIdResolver">Delegate resolving the current tenant identifier from the service provider.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="tenantIdResolver"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddTenantPartitionedCache(
        this IServiceCollection services,
        Func<IServiceProvider, string?> tenantIdResolver)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(tenantIdResolver);

        var existingRegistration = services.LastOrDefault(d => d.ServiceType == typeof(ICacheProvider) && !d.IsKeyedService);
        var lifetime = existingRegistration?.Lifetime ?? ServiceLifetime.Singleton;
        Func<IServiceProvider, ICacheProvider> innerFactory;
        if (existingRegistration is not null)
        {
            if (existingRegistration.ImplementationInstance is not null)
            {
                var instance = (ICacheProvider)existingRegistration.ImplementationInstance;
                innerFactory = _ => instance;
            }
            else if (existingRegistration.ImplementationFactory is not null)
            {
                var factory = existingRegistration.ImplementationFactory;
                var innerServiceKey = new object();
                services.Add(new ServiceDescriptor(
                    typeof(ICacheProvider),
                    innerServiceKey,
                    (sp, _) => (ICacheProvider)factory(sp),
                    existingRegistration.Lifetime));
                innerFactory = sp => sp.GetRequiredKeyedService<ICacheProvider>(innerServiceKey);
            }
            else
            {
                var implType = existingRegistration.ImplementationType!;
                services.TryAdd(ServiceDescriptor.Describe(implType, implType, existingRegistration.Lifetime));
                innerFactory = sp => (ICacheProvider)sp.GetRequiredService(implType);
            }
        }
        else
        {
            innerFactory = sp => sp.GetRequiredService<MemoryCacheProvider>();
        }

        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (IsTenantResolverMarker(services[i]))
            {
                services.RemoveAt(i);
            }
        }

        services.AddSingleton(new TenantResolverMarker(tenantIdResolver));

        services.Add(new ServiceDescriptor(
            typeof(TenantPartitionedCacheProvider),
            sp =>
            {
                var inner = innerFactory(sp);
                return new TenantPartitionedCacheProvider(inner, () => tenantIdResolver(sp));
            },
            lifetime));

        services.Add(new ServiceDescriptor(
            typeof(ICacheProvider),
            sp => sp.GetRequiredService<TenantPartitionedCacheProvider>(),
            lifetime));

        services.Add(new ServiceDescriptor(
            typeof(ITaggedCacheProvider),
            sp => sp.GetRequiredService<TenantPartitionedCacheProvider>(),
            lifetime));

        return services;
    }

    /// <summary>
    /// Re-applies active tenant partitioning around the latest <see cref="ICacheProvider"/> registration if
    /// <see cref="AddTenantPartitionedCache"/> was previously configured on <paramref name="services"/>.
    /// </summary>
    /// <param name="services">The service collection to inspect.</param>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static void ReapplyTenantPartitionIfConfigured(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var marker = services.LastOrDefault(IsTenantResolverMarker);
        if (marker?.ImplementationInstance is TenantResolverMarker entry)
        {
            services.AddTenantPartitionedCache(entry.Resolver);
        }
    }

    private static bool IsTenantResolverMarker(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(TenantResolverMarker);
}
