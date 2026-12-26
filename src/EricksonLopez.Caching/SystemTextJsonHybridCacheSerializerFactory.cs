// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Hybrid;

namespace EricksonLopez.Caching;

/// <summary>
/// Provides a Native AOT-compatible <see cref="IHybridCacheSerializerFactory"/> backed by a source-generated
/// <see cref="JsonSerializerContext"/>. Resolves <see cref="JsonTypeInfo{T}"/> without runtime reflection.
/// </summary>
public sealed class SystemTextJsonHybridCacheSerializerFactory : IHybridCacheSerializerFactory
{
    private readonly JsonSerializerContext _context;

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemTextJsonHybridCacheSerializerFactory"/> class.
    /// </summary>
    /// <param name="context">The source-generated JSON serializer context. Cannot be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="context"/> is <see langword="null"/>.</exception>
    public SystemTextJsonHybridCacheSerializerFactory(JsonSerializerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <summary>
    /// Attempts to create a <see cref="JsonTypeInfoHybridCacheSerializer{T}"/> for <typeparamref name="T"/>
    /// from the configured <see cref="JsonSerializerContext"/>.
    /// </summary>
    /// <typeparam name="T">The cached payload type to resolve serialization metadata for.</typeparam>
    /// <param name="serializer">
    /// When this method returns, contains the created <see cref="IHybridCacheSerializer{T}"/> if <typeparamref name="T"/>
    /// is registered in the context; otherwise, <see langword="null"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if <typeparamref name="T"/> is registered in the configured <see cref="JsonSerializerContext"/>;
    /// otherwise, <see langword="false"/>.
    /// </returns>
    public bool TryCreateSerializer<T>([NotNullWhen(true)] out IHybridCacheSerializer<T>? serializer)
    {
        if (_context.GetTypeInfo(typeof(T)) is JsonTypeInfo<T> typeInfo)
        {
            serializer = new JsonTypeInfoHybridCacheSerializer<T>(typeInfo);
            return true;
        }

        serializer = null;
        return false;
    }
}
