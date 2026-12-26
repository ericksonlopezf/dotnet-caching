// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Result;

namespace EricksonLopez.Caching;

/// <summary>
/// Decorates an <see cref="ICacheProvider"/> to enforce fail-closed tenant isolation by prefixing
/// all cache keys, tags, and bulk operations with the URI-escaped current tenant identifier.
/// </summary>
/// <remarks>
/// Prevents cross-tenant data crossover and cache poisoning using keys formatted as
/// <c>tenant:{escapedTenantId}:{key}</c>. Operations throw <see cref="InvalidOperationException"/>
/// if the configured tenant resolver returns <see langword="null"/>, empty, or whitespace.
/// </remarks>
public sealed class TenantPartitionedCacheProvider : ITaggedCacheProvider
{
    private readonly ICacheProvider _innerProvider;
    private readonly Func<string?> _tenantIdResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="TenantPartitionedCacheProvider"/> class.
    /// </summary>
    /// <param name="innerProvider">The underlying cache provider. Cannot be <see langword="null"/>.</param>
    /// <param name="tenantIdResolver">Delegate resolving the current tenant identifier. Cannot be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="innerProvider"/> or <paramref name="tenantIdResolver"/> is <see langword="null"/>.
    /// </exception>
    public TenantPartitionedCacheProvider(ICacheProvider innerProvider, Func<string?> tenantIdResolver)
    {
        _innerProvider = innerProvider ?? throw new ArgumentNullException(nameof(innerProvider));
        _tenantIdResolver = tenantIdResolver ?? throw new ArgumentNullException(nameof(tenantIdResolver));
    }

    /// <inheritdoc/>
    public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        return _innerProvider.GetAsync<T>(FormatKey(escapedTenantId, key), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<T>> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);

        var escapedTenantId = ResolveRequiredEscapedTenantId();
        var partitionedOptions = PartitionOptionsWithTenant(escapedTenantId, options);
        return _innerProvider.GetOrCreateAsync(FormatKey(escapedTenantId, key), factory, partitionedOptions, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> SetAsync<T>(
        string key,
        T value,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);

        var escapedTenantId = ResolveRequiredEscapedTenantId();
        var partitionedOptions = PartitionOptionsWithTenant(escapedTenantId, options);
        return _innerProvider.SetAsync(FormatKey(escapedTenantId, key), value, partitionedOptions, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> SetWithTagsAsync<T>(
        string key,
        T value,
        IEnumerable<string> tags,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(tags);

        var escapedTenantId = ResolveRequiredEscapedTenantId();
        var partitionedKey = FormatKey(escapedTenantId, key);
        var partitionedTags = (options?.Tags ?? [])
            .Concat(tags)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .Select(t => FormatTag(escapedTenantId, t))
            .ToList();
        var partitionedOptions = PartitionOptionsWithTenant(escapedTenantId, options, partitionedTags);

        if (_innerProvider is ITaggedCacheProvider tagged)
        {
            return tagged.SetWithTagsAsync(partitionedKey, value, partitionedTags, partitionedOptions, cancellationToken);
        }

        return _innerProvider.SetAsync(partitionedKey, value, partitionedOptions, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        return _innerProvider.RemoveAsync(FormatKey(escapedTenantId, key), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        return _innerProvider.RemoveByPrefixAsync(FormatKey(escapedTenantId, prefix), cancellationToken);
    }

    /// <summary>
    /// Evicts all cache entries belonging exclusively to the current resolved tenant namespace.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="Task{TResult}"/> representing the asynchronous operation. The result contains a
    /// <see cref="Result{TValue}"/> indicating whether tenant namespace eviction completed.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The tenant identifier resolver returned <see langword="null"/>, empty, or whitespace.
    /// </exception>
    public Task<Result<bool>> ClearCurrentTenantAsync(CancellationToken cancellationToken = default)
    {
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        return _innerProvider.RemoveByPrefixAsync($"tenant:{escapedTenantId}:", cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<long>> RemoveManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        var partitionedKeys = keys
            .Where(k => !string.IsNullOrEmpty(k))
            .Select(k => FormatKey(escapedTenantId, k));
        return _innerProvider.RemoveManyAsync(partitionedKeys, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<Result<IReadOnlyDictionary<string, T>>> GetManyAsync<T>(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();

        var escapedTenantId = ResolveRequiredEscapedTenantId();
        var keyMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!string.IsNullOrEmpty(key))
            {
                keyMap[FormatKey(escapedTenantId, key)] = key;
            }
        }

        var innerResult = await _innerProvider.GetManyAsync<T>(keyMap.Keys, cancellationToken).ConfigureAwait(false);
        if (innerResult.IsFailure)
        {
            return innerResult;
        }

        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var kvp in innerResult.Value)
        {
            if (keyMap.TryGetValue(kvp.Key, out var originalKey))
            {
                result[originalKey] = kvp.Value;
            }
        }

        return Result<IReadOnlyDictionary<string, T>>.Success(result);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> SetManyAsync<T>(
        IEnumerable<KeyValuePair<string, T>> items,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var itemList = items.ToList();
        foreach (var kvp in itemList)
        {
            ArgumentNullException.ThrowIfNull(kvp.Key);
        }

        var escapedTenantId = ResolveRequiredEscapedTenantId();
        var partitionedOptions = PartitionOptionsWithTenant(escapedTenantId, options);
        var partitionedItems = itemList.Select(kvp => new KeyValuePair<string, T>(FormatKey(escapedTenantId, kvp.Key), kvp.Value));
        return _innerProvider.SetManyAsync(partitionedItems, partitionedOptions, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> ExpireAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        return _innerProvider.ExpireAsync(FormatKey(escapedTenantId, key), timeToLive, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        return _innerProvider.RefreshAsync(FormatKey(escapedTenantId, key), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var escapedTenantId = ResolveRequiredEscapedTenantId();
        return _innerProvider.ExistsAsync(FormatKey(escapedTenantId, key), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Result<bool>> RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);

        var escapedTenantId = ResolveRequiredEscapedTenantId();
        if (_innerProvider is ITaggedCacheProvider tagged)
        {
            return tagged.RemoveByTagAsync(FormatTag(escapedTenantId, tag), cancellationToken);
        }

        return Task.FromResult(Result<bool>.Failure(new Error(
            "Cache.TagsNotSupported",
            $"The inner cache provider '{_innerProvider.GetType().Name}' does not implement ITaggedCacheProvider.")));
    }

    /// <inheritdoc/>
    public Task<Result<bool>> RemoveByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var escapedTenantId = ResolveRequiredEscapedTenantId();
        var partitionedTags = tags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => FormatTag(escapedTenantId, t))
            .ToList();
        if (_innerProvider is ITaggedCacheProvider tagged)
        {
            return tagged.RemoveByTagsAsync(partitionedTags, cancellationToken);
        }

        return Task.FromResult(Result<bool>.Failure(new Error(
            "Cache.TagsNotSupported",
            $"The inner cache provider '{_innerProvider.GetType().Name}' does not implement ITaggedCacheProvider.")));
    }

    private string ResolveRequiredEscapedTenantId()
    {
        var tenantId = _tenantIdResolver();
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new InvalidOperationException(
                "Current tenant context is null, empty, or whitespace. TenantPartitionedCacheProvider fails closed and refuses fallback to a shared default namespace.");
        }

        return Uri.EscapeDataString(tenantId);
    }

    private static CacheEntryOptions? PartitionOptionsWithTenant(
        string escapedTenantId,
        CacheEntryOptions? options,
        IReadOnlyList<string>? overridePartitionedTags = null)
    {
        if (overridePartitionedTags is null && options?.Tags is null)
        {
            return options;
        }

        var partitionedTags = overridePartitionedTags ?? options!.Tags!
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => FormatTag(escapedTenantId, t))
            .ToList();

        if (options is HybridCacheEntryOptions hybrid)
        {
            return new HybridCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = hybrid.AbsoluteExpirationRelativeToNow,
                SlidingExpiration = hybrid.SlidingExpiration,
                FailSafeMaxStale = hybrid.FailSafeMaxStale,
                LocalCacheDuration = hybrid.LocalCacheDuration,
                DistributedCacheDuration = hybrid.DistributedCacheDuration,
                Tags = partitionedTags
            };
        }

        return new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = options?.AbsoluteExpirationRelativeToNow,
            SlidingExpiration = options?.SlidingExpiration,
            FailSafeMaxStale = options?.FailSafeMaxStale,
            Tags = partitionedTags
        };
    }

    private static string FormatKey(string escapedTenantId, string key) =>
        $"tenant:{escapedTenantId}:{key}";

    private static string FormatTag(string escapedTenantId, string tag) =>
        $"tenant:{escapedTenantId}:tag:{tag}";
}
