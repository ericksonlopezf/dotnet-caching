// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace EricksonLopez.Caching.Redis;

/// <summary>
/// Provides extension methods for registering the Redis cache provider and distributed cache services in Dependency Injection.
/// </summary>
public static class CachingRedisServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Redis-backed L2 cache provider as the singleton <see cref="ICacheProvider"/> and
    /// <see cref="ITaggedCacheProvider"/> implementation using <paramref name="configure"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Delegate to configure <see cref="RedisCacheOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddRedisCaching(
        this IServiceCollection services,
        Action<RedisCacheOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.Configure(configure);
        RegisterCoreRedisServices(services);

        services.TryAddSingleton<IConnectionMultiplexer>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<RedisCacheOptions>>().Value;
            return ConnectionMultiplexer.Connect(options.Configuration);
        });

        RegisterRedisProviderBindings(services);
        return services;
    }

    /// <summary>
    /// Registers the Redis-backed L2 cache provider as the singleton <see cref="ICacheProvider"/> and
    /// <see cref="ITaggedCacheProvider"/> implementation using an existing <see cref="IConnectionMultiplexer"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionMultiplexer">An existing Redis connection multiplexer.</param>
    /// <param name="configure">Optional delegate to configure <see cref="RedisCacheOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="connectionMultiplexer"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddRedisCaching(
        this IServiceCollection services,
        IConnectionMultiplexer connectionMultiplexer,
        Action<RedisCacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectionMultiplexer);

        ConfigureOrInitializeOptions(services, configure);
        RegisterCoreRedisServices(services);
        services.TryAddSingleton(connectionMultiplexer);

        RegisterRedisProviderBindings(services);
        return services;
    }

    /// <summary>
    /// Registers the Redis-backed L2 cache provider using a factory to resolve or pre-warm <see cref="IConnectionMultiplexer"/>.
    /// Enables non-blocking, deferred, or custom multiplexer lifecycle management.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionMultiplexerFactory">Factory resolving the connection multiplexer.</param>
    /// <param name="configure">Optional delegate to configure <see cref="RedisCacheOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="connectionMultiplexerFactory"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddRedisCaching(
        this IServiceCollection services,
        Func<IServiceProvider, IConnectionMultiplexer> connectionMultiplexerFactory,
        Action<RedisCacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectionMultiplexerFactory);

        ConfigureOrInitializeOptions(services, configure);
        RegisterCoreRedisServices(services);
        services.TryAddSingleton(connectionMultiplexerFactory);

        RegisterRedisProviderBindings(services);
        return services;
    }

    /// <summary>
    /// Registers <see cref="RedisDistributedCache"/> as the singleton <see cref="IDistributedCache"/> and
    /// <see cref="IBufferDistributedCache"/> L2 backend (for use with <see cref="Microsoft.Extensions.Caching.Hybrid.HybridCache"/>
    /// and <see cref="CachingServiceCollectionExtensions.AddMicrosoftHybridCache"/>) without replacing <see cref="ICacheProvider"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Delegate to configure <see cref="RedisCacheOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddRedisDistributedCache(
        this IServiceCollection services,
        Action<RedisCacheOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.Configure(configure);
        services.TryAddSingleton<IConnectionMultiplexer>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<RedisCacheOptions>>().Value;
            return ConnectionMultiplexer.Connect(options.Configuration);
        });

        RegisterDistributedCacheBindings(services);
        return services;
    }

    /// <summary>
    /// Registers <see cref="RedisDistributedCache"/> as the singleton <see cref="IDistributedCache"/> and
    /// <see cref="IBufferDistributedCache"/> using an existing <see cref="IConnectionMultiplexer"/>
    /// without replacing <see cref="ICacheProvider"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionMultiplexer">An existing Redis connection multiplexer.</param>
    /// <param name="configure">Optional delegate to configure <see cref="RedisCacheOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="connectionMultiplexer"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddRedisDistributedCache(
        this IServiceCollection services,
        IConnectionMultiplexer connectionMultiplexer,
        Action<RedisCacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectionMultiplexer);

        ConfigureOrInitializeOptions(services, configure);
        services.TryAddSingleton(connectionMultiplexer);

        RegisterDistributedCacheBindings(services);
        return services;
    }

    /// <summary>
    /// Registers <see cref="RedisDistributedCache"/> as the singleton <see cref="IDistributedCache"/> and
    /// <see cref="IBufferDistributedCache"/> using a factory to resolve <see cref="IConnectionMultiplexer"/>
    /// without replacing <see cref="ICacheProvider"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionMultiplexerFactory">Factory resolving the connection multiplexer.</param>
    /// <param name="configure">Optional delegate to configure <see cref="RedisCacheOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="connectionMultiplexerFactory"/> is <see langword="null"/>.
    /// </exception>
    public static IServiceCollection AddRedisDistributedCache(
        this IServiceCollection services,
        Func<IServiceProvider, IConnectionMultiplexer> connectionMultiplexerFactory,
        Action<RedisCacheOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectionMultiplexerFactory);

        ConfigureOrInitializeOptions(services, configure);
        services.TryAddSingleton(connectionMultiplexerFactory);

        RegisterDistributedCacheBindings(services);
        return services;
    }

    private static void ConfigureOrInitializeOptions(IServiceCollection services, Action<RedisCacheOptions>? configure)
    {
        if (configure is not null)
        {
            services.Configure(configure);
        }
        else
        {
            services.AddOptions<RedisCacheOptions>();
        }
    }

    private static void RegisterCoreRedisServices(IServiceCollection services)
    {
        services.TryAdd(ServiceDescriptor.Singleton(typeof(ILogger<>), typeof(NullLogger<>)));
        services.TryAddSingleton<ICacheSerializer>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<RedisCacheOptions>>().Value;
            if (opts.Serializer is not null)
            {
                return opts.Serializer;
            }

            if (opts.JsonSerializerContext is not null)
            {
                return new SystemTextJsonCacheSerializer(opts.JsonSerializerContext);
            }

            return SystemTextJsonCacheSerializer.Default;
        });
    }

    private static void RegisterRedisProviderBindings(IServiceCollection services)
    {
        RegisterDistributedCacheBindings(services);
        services.AddSingleton<RedisCacheProvider>();
        services.AddSingleton<ICacheProvider>(sp => sp.GetRequiredService<RedisCacheProvider>());
        services.AddSingleton<ITaggedCacheProvider>(sp => sp.GetRequiredService<RedisCacheProvider>());
        CachingServiceCollectionExtensions.ReapplyTenantPartitionIfConfigured(services);
    }

    private static void RegisterDistributedCacheBindings(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<RedisDistributedCache>();
        services.TryAddSingleton<IDistributedCache>(sp => sp.GetRequiredService<RedisDistributedCache>());
        services.TryAddSingleton<IBufferDistributedCache>(sp => sp.GetRequiredService<RedisDistributedCache>());
    }
}
