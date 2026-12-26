// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace EricksonLopez.Caching;

/// <summary>
/// Provides the default <see cref="ICacheSerializer"/> implementation using <see cref="JsonSerializer"/>.
/// Supports source-generated <see cref="JsonSerializerContext"/> for reflection-free Native AOT execution.
/// </summary>
/// <remarks>
/// When constructed with a <see cref="JsonSerializerContext"/>, attempting to serialize or deserialize a type
/// not registered on that context throws <see cref="InvalidOperationException"/>.
/// </remarks>
public sealed class SystemTextJsonCacheSerializer : ICacheSerializer
{
    private readonly JsonSerializerOptions _options;
    private readonly JsonSerializerContext? _context;

    /// <summary>
    /// Gets the default singleton instance configured with default serialization options.
    /// For Native AOT deployments, construct an instance with a source-generated <see cref="JsonSerializerContext"/>.
    /// </summary>
    public static SystemTextJsonCacheSerializer Default { get; } = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemTextJsonCacheSerializer"/> class backed by a
    /// source-generated <see cref="JsonSerializerContext"/> for reflection-free Native AOT serialization.
    /// </summary>
    /// <param name="context">The source-generated JSON serializer context. Cannot be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public SystemTextJsonCacheSerializer(JsonSerializerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _options = context.Options;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemTextJsonCacheSerializer"/> class.
    /// </summary>
    /// <param name="options">Optional custom <see cref="JsonSerializerOptions"/>.</param>
    [UnconditionalSuppressMessage("AOT", "IL2026",
        Justification = "Options-based constructor supports TypeInfoResolverChain; strict AOT callers can use the JsonSerializerContext constructor.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Options-based constructor supports TypeInfoResolverChain; strict AOT callers can use the JsonSerializerContext constructor.")]
    public SystemTextJsonCacheSerializer(JsonSerializerOptions? options = null)
    {
        _options = options ?? JsonSerializerOptions.Default;
    }

    /// <inheritdoc />
    [UnconditionalSuppressMessage("AOT", "IL2026",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    public string Serialize<T>(T value) =>
        _context is not null
            ? JsonSerializer.Serialize(value, ResolveTypeInfo<T>())
            : JsonSerializer.Serialize(value, _options);

    /// <inheritdoc />
    [UnconditionalSuppressMessage("AOT", "IL2026",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    public T? Deserialize<T>(string value) =>
        _context is not null
            ? JsonSerializer.Deserialize(value, ResolveTypeInfo<T>())
            : JsonSerializer.Deserialize<T>(value, _options);

    /// <inheritdoc />
    [UnconditionalSuppressMessage("AOT", "IL2026",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    public byte[] SerializeToUtf8Bytes<T>(T value) =>
        _context is not null
            ? JsonSerializer.SerializeToUtf8Bytes(value, ResolveTypeInfo<T>())
            : JsonSerializer.SerializeToUtf8Bytes(value, _options);

    /// <inheritdoc />
    [UnconditionalSuppressMessage("AOT", "IL2026",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "When constructed with JsonSerializerContext, resolves source-generated JsonTypeInfo<T> without reflection.")]
    public T? DeserializeFromUtf8Bytes<T>(byte[] bytes) =>
        _context is not null
            ? JsonSerializer.Deserialize(bytes, ResolveTypeInfo<T>())
            : JsonSerializer.Deserialize<T>(bytes, _options);

    private JsonTypeInfo<T> ResolveTypeInfo<T>()
    {
        if (_context!.GetTypeInfo(typeof(T)) is JsonTypeInfo<T> typeInfo)
        {
            return typeInfo;
        }

        throw new InvalidOperationException(
            $"Type '{typeof(T)}' is not registered on JsonSerializerContext '{_context.GetType().Name}'. Add [JsonSerializable(typeof({typeof(T).Name}))] to your context.");
    }
}
