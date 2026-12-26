// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Hybrid;

namespace EricksonLopez.Caching;

/// <summary>
/// Represents a Native AOT-compatible <see cref="IHybridCacheSerializer{T}"/> backed by a source-generated <see cref="JsonTypeInfo{T}"/>.
/// Performs zero runtime reflection during serialization and deserialization.
/// </summary>
/// <typeparam name="T">The cached payload type.</typeparam>
public sealed class JsonTypeInfoHybridCacheSerializer<T> : IHybridCacheSerializer<T>
{
    private readonly JsonTypeInfo<T> _typeInfo;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonTypeInfoHybridCacheSerializer{T}"/> class.
    /// </summary>
    /// <param name="typeInfo">The source-generated <see cref="JsonTypeInfo{T}"/> metadata. Cannot be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="typeInfo"/> is <see langword="null"/>.</exception>
    public JsonTypeInfoHybridCacheSerializer(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _typeInfo = typeInfo;
    }

    /// <summary>
    /// Deserializes a UTF-8 JSON byte sequence into an instance of <typeparamref name="T"/> using the source-generated metadata.
    /// </summary>
    /// <param name="source">The UTF-8 encoded JSON byte sequence to deserialize.</param>
    /// <returns>The deserialized <typeparamref name="T"/> instance.</returns>
    public T Deserialize(ReadOnlySequence<byte> source)
    {
        var reader = new Utf8JsonReader(source);
        return JsonSerializer.Deserialize(ref reader, _typeInfo)!;
    }

    /// <summary>
    /// Serializes the specified <typeparamref name="T"/> value as UTF-8 JSON into the target buffer writer using the source-generated metadata.
    /// </summary>
    /// <param name="value">The value to serialize.</param>
    /// <param name="target">The destination buffer writer receiving the UTF-8 JSON payload.</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> is <see langword="null"/>.</exception>
    public void Serialize(T value, IBufferWriter<byte> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        using var writer = new Utf8JsonWriter(target);
        JsonSerializer.Serialize(writer, value, _typeInfo);
    }
}
