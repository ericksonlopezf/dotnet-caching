// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Result;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;

namespace EricksonLopez.Caching;

/// <summary>
/// Represents an <see cref="ITaggedCacheProvider"/> backed by <see cref="Microsoft.Extensions.Caching.Hybrid.HybridCache"/>.
/// Bridges .NET native L1/L2 stampede protection, tag invalidation, and Native AOT serialization with
/// <see cref="Result{TValue}"/> error semantics, OpenTelemetry <see cref="CacheDiagnostics"/>, and multi-tenant isolation.
/// </summary>
public sealed class MicrosoftHybridCacheProvider : ITaggedCacheProvider
{
    private const string ProviderName = "microsoft-hybrid";
    private const string TenantKeyPrefix = "tenant:";
    private const string InternalTenantTagPrefix = "__tenant:";
    private const int MaxTrackedKeys = 16_384;

    private static readonly Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions ReadOnlyProbeOptions = new()
    {
        Flags = HybridCacheEntryFlags.DisableUnderlyingData
            | HybridCacheEntryFlags.DisableLocalCacheWrite
            | HybridCacheEntryFlags.DisableDistributedCacheWrite
    };

    private readonly HybridCache _hybridCache;
    private readonly IMemoryCache? _localCache;
    private readonly IDistributedCache? _distributedCache;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, long> _trackedKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="MicrosoftHybridCacheProvider"/> class.
    /// </summary>
    /// <param name="hybridCache">The underlying Microsoft <see cref="HybridCache"/> instance. Cannot be <see langword="null"/>.</param>
    /// <param name="timeProvider">Optional time abstraction used for key-tracking timestamps. Defaults to <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="hybridCache"/> is <see langword="null"/>.</exception>
    public MicrosoftHybridCacheProvider(
        HybridCache hybridCache,
        TimeProvider? timeProvider = null)
        : this(hybridCache, localCache: null, distributedCache: null, timeProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MicrosoftHybridCacheProvider"/> class with optional
    /// direct L1/L2 probes for <see cref="ExistsAsync"/>.
    /// </summary>
    /// <param name="hybridCache">The underlying Microsoft <see cref="HybridCache"/> instance. Cannot be <see langword="null"/>.</param>
    /// <param name="localCache">Optional L1 <see cref="IMemoryCache"/> backing <paramref name="hybridCache"/>.</param>
    /// <param name="distributedCache">Optional L2 <see cref="IDistributedCache"/> backing <paramref name="hybridCache"/>.</param>
    /// <param name="timeProvider">Optional time abstraction. Defaults to <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="hybridCache"/> is <see langword="null"/>.</exception>
    public MicrosoftHybridCacheProvider(
        HybridCache hybridCache,
        IMemoryCache? localCache,
        IDistributedCache? distributedCache,
        TimeProvider? timeProvider = null)
    {
        _hybridCache = hybridCache ?? throw new ArgumentNullException(nameof(hybridCache));
        _localCache = localCache;
        _distributedCache = distributedCache;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get", ProviderName, key);

        try
        {
            var value = await _hybridCache.GetOrCreateAsync<byte, T?>(
                key,
                0,
                static (_, _) => new ValueTask<T?>(default(T?)),
                ReadOnlyProbeOptions,
                tags: null,
                cancellationToken).ConfigureAwait(false);

            if (!EqualityComparer<T?>.Default.Equals(value, default))
            {
                CacheDiagnostics.RecordHit(ProviderName, nameof(GetAsync));
                return Result<T?>.Success(value);
            }

            if (_localCache is not null || _distributedCache is not null)
            {
                var existsResult = await ExistsCoreAsync(key, cancellationToken).ConfigureAwait(false);
                if (existsResult)
                {
                    CacheDiagnostics.RecordHit(ProviderName, nameof(GetAsync));
                    return Result<T?>.Success(value);
                }
            }

            CacheDiagnostics.RecordMiss(ProviderName, nameof(GetAsync));
            return Result<T?>.Success(default);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_GET_FAILED");
            return Result<T?>.Failure(new Error("Cache.Hybrid.GetFailed", $"HybridCache get failed for key '{key}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<T>> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get_or_create", ProviderName, key);

        TrackKey(key);
        var mappedOptions = MapOptions(options);
        var effectiveTags = BuildEffectiveTags(key, options?.Tags, additionalTags: null);

        try
        {
            var value = await _hybridCache.GetOrCreateAsync(
                key,
                factory,
                static (f, ct) => new ValueTask<T>(f(ct)),
                mappedOptions,
                effectiveTags,
                cancellationToken).ConfigureAwait(false);

            return Result<T>.Success(value);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "FACTORY_FAILED");
            return Result<T>.Failure(new Error("Cache.Hybrid.FactoryFailed", $"HybridCache get-or-create failed for key '{key}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> SetAsync<T>(
        string key,
        T value,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set", ProviderName, key);

        TrackKey(key);
        var mappedOptions = MapOptions(options);
        var effectiveTags = BuildEffectiveTags(key, options?.Tags, additionalTags: null);

        try
        {
            await _hybridCache.SetAsync(key, value, mappedOptions, effectiveTags, cancellationToken).ConfigureAwait(false);
            return Result<bool>.Success(true);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_SET_FAILED");
            return Result<bool>.Failure(new Error("Cache.Hybrid.SetFailed", $"HybridCache set failed for key '{key}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> SetWithTagsAsync<T>(
        string key,
        T value,
        IEnumerable<string> tags,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(tags);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set_with_tags", ProviderName, key);

        TrackKey(key);
        var mappedOptions = MapOptions(options);
        var effectiveTags = BuildEffectiveTags(key, options?.Tags, tags);

        try
        {
            await _hybridCache.SetAsync(key, value, mappedOptions, effectiveTags, cancellationToken).ConfigureAwait(false);
            return Result<bool>.Success(true);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_TAG_SET_FAILED");
            return Result<bool>.Failure(new Error("Cache.Hybrid.TagSetFailed", $"HybridCache tagged set failed for key '{key}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove", ProviderName, key);

        _trackedKeys.TryRemove(key, out _);

        try
        {
            await _hybridCache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            CacheDiagnostics.RecordEviction(ProviderName, "explicit");
            return Result<bool>.Success(true);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_REMOVE_FAILED");
            return Result<bool>.Failure(new Error("Cache.Hybrid.RemoveFailed", $"HybridCache remove failed for key '{key}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<long>> RemoveManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_many", ProviderName, "multiple");

        var keyList = keys
            .Where(static k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (keyList.Count == 0)
        {
            return Result<long>.Success(0);
        }

        foreach (var k in keyList)
        {
            _trackedKeys.TryRemove(k, out _);
        }

        try
        {
            await _hybridCache.RemoveAsync(keyList, cancellationToken).ConfigureAwait(false);
            CacheDiagnostics.RecordEviction(ProviderName, "explicit_bulk", keyList.Count);
            return Result<long>.Success(keyList.Count);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_REMOVE_MANY_FAILED");
            return Result<long>.Failure(new Error("Cache.Hybrid.RemoveManyFailed", $"HybridCache bulk remove failed: {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_prefix", ProviderName, prefix);

        var matchedKeys = new List<string>();
        foreach (var trackedKey in _trackedKeys.Keys)
        {
            if (trackedKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (_trackedKeys.TryRemove(trackedKey, out _))
                {
                    matchedKeys.Add(trackedKey);
                }
            }
        }

        try
        {
            if (TryExtractTenantNamespaceTag(prefix, requireExactTenantRoot: true, out var tenantTag))
            {
                await _hybridCache.RemoveByTagAsync(tenantTag, cancellationToken).ConfigureAwait(false);
            }

            if (matchedKeys.Count > 0)
            {
                await _hybridCache.RemoveAsync(matchedKeys, cancellationToken).ConfigureAwait(false);
                CacheDiagnostics.RecordEviction(ProviderName, "prefix", matchedKeys.Count);
            }

            return Result<bool>.Success(true);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_PREFIX_REMOVE_FAILED");
            return Result<bool>.Failure(new Error("Cache.Hybrid.PrefixRemoveFailed", $"HybridCache prefix remove failed for '{prefix}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("exists", ProviderName, key);

        try
        {
            var exists = await ExistsCoreAsync(key, cancellationToken).ConfigureAwait(false);
            return Result<bool>.Success(exists);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_EXISTS_FAILED");
            return Result<bool>.Failure(new Error("Cache.Hybrid.ExistsFailed", $"HybridCache existence check failed for key '{key}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_tag", ProviderName, tag);

        try
        {
            await _hybridCache.RemoveByTagAsync(tag, cancellationToken).ConfigureAwait(false);
            CacheDiagnostics.RecordEviction(ProviderName, "tag");
            return Result<bool>.Success(true);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_TAG_REMOVE_FAILED");
            return Result<bool>.Failure(new Error("Cache.Hybrid.TagRemoveFailed", $"HybridCache tag remove failed for '{tag}': {ex.Message}"));
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_tags", ProviderName, "multiple");

        var tagList = tags
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (tagList.Count == 0)
        {
            return Result<bool>.Success(true);
        }

        try
        {
            await _hybridCache.RemoveByTagAsync(tagList, cancellationToken).ConfigureAwait(false);
            CacheDiagnostics.RecordEviction(ProviderName, "tag", tagList.Count);
            return Result<bool>.Success(true);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "HYBRID_TAGS_REMOVE_FAILED");
            return Result<bool>.Failure(new Error("Cache.Hybrid.TagsRemoveFailed", $"HybridCache multi-tag remove failed: {ex.Message}"));
        }
    }

    private async Task<bool> ExistsCoreAsync(string key, CancellationToken cancellationToken)
    {
        if (_localCache is not null && _localCache.TryGetValue(key, out _))
        {
            return true;
        }

        if (_distributedCache is not null)
        {
            var payload = await _distributedCache.GetAsync(key, cancellationToken).ConfigureAwait(false);
            return payload is not null;
        }

        return _trackedKeys.ContainsKey(key);
    }

    private void TrackKey(string key)
    {
        if (!_trackedKeys.ContainsKey(key) && _trackedKeys.Count >= MaxTrackedKeys)
        {
            string? oldestKey = null;
            var oldestTicks = long.MaxValue;
            foreach (var kvp in _trackedKeys)
            {
                if (kvp.Value < oldestTicks)
                {
                    oldestTicks = kvp.Value;
                    oldestKey = kvp.Key;
                }
            }

            if (oldestKey is not null)
            {
                _trackedKeys.TryRemove(oldestKey, out _);
            }
        }

        _trackedKeys[key] = _timeProvider.GetUtcNow().UtcTicks;
    }

    private static List<string>? BuildEffectiveTags(
        string key,
        IReadOnlyCollection<string>? optionsTags,
        IEnumerable<string>? additionalTags)
    {
        List<string>? tagList = null;

        if (TryExtractTenantNamespaceTag(key, requireExactTenantRoot: false, out var tenantTag))
        {
            tagList = [tenantTag];
        }

        if (optionsTags is not null)
        {
            foreach (var tag in optionsTags)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    tagList ??= [];
                    if (!tagList.Contains(tag, StringComparer.Ordinal))
                    {
                        tagList.Add(tag);
                    }
                }
            }
        }

        if (additionalTags is not null)
        {
            foreach (var tag in additionalTags)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    tagList ??= [];
                    if (!tagList.Contains(tag, StringComparer.Ordinal))
                    {
                        tagList.Add(tag);
                    }
                }
            }
        }

        return tagList;
    }

    private static bool TryExtractTenantNamespaceTag(string keyOrPrefix, bool requireExactTenantRoot, out string tenantTag)
    {
        if (!keyOrPrefix.StartsWith(TenantKeyPrefix, StringComparison.Ordinal))
        {
            tenantTag = string.Empty;
            return false;
        }

        var remainder = keyOrPrefix.AsSpan(TenantKeyPrefix.Length);
        var separatorIndex = remainder.IndexOf(':');
        if (separatorIndex <= 0)
        {
            tenantTag = string.Empty;
            return false;
        }

        if (requireExactTenantRoot && separatorIndex != remainder.Length - 1)
        {
            tenantTag = string.Empty;
            return false;
        }

        var escapedTenant = remainder[..separatorIndex];
        tenantTag = string.Concat(InternalTenantTagPrefix, escapedTenant);
        return true;
    }

    private static Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions? MapOptions(CacheEntryOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        if (options is HybridCacheEntryOptions hybrid)
        {
            return new Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions
            {
                Expiration = hybrid.DistributedCacheDuration ?? hybrid.AbsoluteExpirationRelativeToNow ?? hybrid.SlidingExpiration,
                LocalCacheExpiration = hybrid.LocalCacheDuration ?? hybrid.AbsoluteExpirationRelativeToNow ?? hybrid.SlidingExpiration
            };
        }

        var duration = options.AbsoluteExpirationRelativeToNow ?? options.SlidingExpiration;
        if (!duration.HasValue)
        {
            return null;
        }

        return new Microsoft.Extensions.Caching.Hybrid.HybridCacheEntryOptions
        {
            Expiration = duration,
            LocalCacheExpiration = duration
        };
    }

    private static bool IsNonDegradable(Exception ex) =>
        ex is OperationCanceledException or ArgumentException;
}
