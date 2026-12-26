// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Caching;

/// <summary>
/// Defines an abstraction for serializing and deserializing cached objects for distributed cache stores.
/// </summary>
public interface ICacheSerializer
{
    /// <summary>
    /// Serializes <paramref name="value"/> to a string payload for distributed cache storage.
    /// </summary>
    /// <typeparam name="T">Target value type to serialize.</typeparam>
    /// <param name="value">Value instance to serialize; may be <see langword="null"/> when <typeparamref name="T"/> is nullable.</param>
    /// <returns>Non-null serialized string representation suitable for <see cref="Deserialize{T}(string)"/>.</returns>
    string Serialize<T>(T value);

    /// <summary>
    /// Deserializes a string payload produced by <see cref="Serialize{T}(T)"/> into <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">Target CLR type to materialize.</typeparam>
    /// <param name="value">Non-null serialized string payload.</param>
    /// <returns>The materialized <typeparamref name="T"/> instance, or <see langword="null"/> when the payload encodes null.</returns>
    T? Deserialize<T>(string value);

    /// <summary>
    /// Serializes <paramref name="value"/> directly to a UTF-8 encoded byte array, avoiding intermediate string allocations.
    /// </summary>
    /// <typeparam name="T">Target value type to serialize.</typeparam>
    /// <param name="value">Value instance to serialize; may be <see langword="null"/> when <typeparamref name="T"/> is nullable.</param>
    /// <returns>Non-null UTF-8 encoded payload bytes suitable for <see cref="DeserializeFromUtf8Bytes{T}(byte[])"/>.</returns>
    byte[] SerializeToUtf8Bytes<T>(T value);

    /// <summary>
    /// Deserializes a UTF-8 encoded byte payload into <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">Target CLR type to materialize.</typeparam>
    /// <param name="bytes">Non-null UTF-8 encoded payload buffer.</param>
    /// <returns>The materialized <typeparamref name="T"/> instance, or <see langword="null"/> when the payload encodes null.</returns>
    T? DeserializeFromUtf8Bytes<T>(byte[] bytes);
}
