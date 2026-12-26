// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Result;

namespace EricksonLopez.Caching;

/// <summary>
/// Represents a multi-tier hybrid cache provider coordinating an in-memory L1 cache with a distributed L2 cache.
/// </summary>
/// <remarks>
/// Provides tiered TTL configuration via <see cref="HybridCacheEntryOptions"/>, bounded L2-to-L1 promotion,
/// fail-closed removal defaults, degraded L2 read fallback, and tag-based invalidation.
/// </remarks>
public sealed class HybridCacheProvider : ITaggedCacheProvider
{
    private const string ProviderName = "hybrid";

    /// <summary>
    /// Defines the default bounded local L1 TTL applied when promoting an L2 hit into L1 without per-entry metadata (30 seconds).
    /// </summary>
    public static readonly TimeSpan DefaultLocalPromotionDuration = TimeSpan.FromSeconds(30);

    private readonly ICacheProvider _localCache;
    private readonly ICacheProvider _distributedCache;
    private readonly bool _failOpenOnRemoval;
    private readonly CacheEntryOptions _promotionOptions;

    /// <summary>
    /// Initializes a new instance of the <see cref="HybridCacheProvider"/> class with strict fail-closed removal semantics.
    /// </summary>
    /// <param name="localCache">The L1 fast local in-memory cache. Cannot be <see langword="null"/>.</param>
    /// <param name="distributedCache">The L2 shared distributed cache. Cannot be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="localCache"/> or <paramref name="distributedCache"/> is <see langword="null"/>.
    /// </exception>
    public HybridCacheProvider(
        ICacheProvider localCache,
        ICacheProvider distributedCache)
        : this(localCache, distributedCache, failOpenOnRemoval: false, defaultLocalPromotionDuration: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="HybridCacheProvider"/> class with configurable removal fault tolerance.
    /// </summary>
    /// <param name="localCache">The L1 fast local in-memory cache. Cannot be <see langword="null"/>.</param>
    /// <param name="distributedCache">The L2 shared distributed cache. Cannot be <see langword="null"/>.</param>
    /// <param name="failOpenOnRemoval">
    /// If <see langword="true"/>, failures in L2 during removal/invalidation are degraded and reported as success.
    /// Defaults to <see langword="false"/> on the 2-argument constructor to guarantee fail-closed distributed invalidation.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="localCache"/> or <paramref name="distributedCache"/> is <see langword="null"/>.
    /// </exception>
    public HybridCacheProvider(
        ICacheProvider localCache,
        ICacheProvider distributedCache,
        bool failOpenOnRemoval)
        : this(localCache, distributedCache, failOpenOnRemoval, defaultLocalPromotionDuration: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="HybridCacheProvider"/> class with configurable removal fault tolerance
    /// and bounded L2-to-L1 promotion duration.
    /// </summary>
    /// <param name="localCache">The L1 fast local in-memory cache. Cannot be <see langword="null"/>.</param>
    /// <param name="distributedCache">The L2 shared distributed cache. Cannot be <see langword="null"/>.</param>
    /// <param name="failOpenOnRemoval">Whether L2 removal failures should fail open.</param>
    /// <param name="defaultLocalPromotionDuration">
    /// Optional bounded TTL assigned to L1 entries promoted from L2 during <see cref="GetAsync{T}"/> or <see cref="GetManyAsync{T}"/>.
    /// Defaults to <see cref="DefaultLocalPromotionDuration"/> (30 seconds).
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="localCache"/> or <paramref name="distributedCache"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="defaultLocalPromotionDuration"/> is less than or equal to <see cref="TimeSpan.Zero"/>
    /// or exceeds <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// </exception>
    public HybridCacheProvider(
        ICacheProvider localCache,
        ICacheProvider distributedCache,
        bool failOpenOnRemoval,
        TimeSpan? defaultLocalPromotionDuration)
    {
        _localCache = localCache ?? throw new ArgumentNullException(nameof(localCache));
        _distributedCache = distributedCache ?? throw new ArgumentNullException(nameof(distributedCache));
        _failOpenOnRemoval = failOpenOnRemoval;
        _promotionOptions = CacheEntryOptions.FromAbsolute(defaultLocalPromotionDuration ?? DefaultLocalPromotionDuration);
    }

    /// <inheritdoc />
    public async Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get", ProviderName, key);

        var (l1Hit, l1Value) = await TryReadL1Async<T>(key, cancellationToken).ConfigureAwait(false);
        if (l1Hit)
        {
            CacheDiagnostics.RecordHit(ProviderName, "L1");
            return Result<T?>.Success(l1Value);
        }

        var (l2Status, l2Value) = await TryReadL2Async<T>(key, cancellationToken).ConfigureAwait(false);
        if (l2Status == L2ProbeStatus.Hit)
        {
            CacheDiagnostics.RecordHit(ProviderName, "L2");
            await _localCache.SetAsync(key, l2Value!, _promotionOptions, cancellationToken).ConfigureAwait(false);
            return Result<T?>.Success(l2Value);
        }

        CacheDiagnostics.RecordMiss(ProviderName);
        return Result<T?>.Success(default);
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

        var (l1Hit, l1Value) = await TryReadL1Async<T>(key, cancellationToken).ConfigureAwait(false);
        if (l1Hit)
        {
            CacheDiagnostics.RecordHit(ProviderName, "L1");
            return Result<T>.Success(l1Value!);
        }

        var (l2Status, l2Value) = await TryReadL2Async<T>(key, cancellationToken).ConfigureAwait(false);
        if (l2Status == L2ProbeStatus.Hit)
        {
            CacheDiagnostics.RecordHit(ProviderName, "L2");
            await _localCache.SetAsync(key, l2Value!, _promotionOptions, cancellationToken).ConfigureAwait(false);
            return Result<T>.Success(l2Value!);
        }

        var l2Faulted = l2Status == L2ProbeStatus.Faulted;
        var (l1Options, l2Options) = SplitTierOptions(options);

        return await _localCache.GetOrCreateAsync(
            key,
            async ct =>
            {
                if (!l2Faulted)
                {
                    var (recheckStatus, recheckValue) = await TryReadL2Async<T>(key, ct).ConfigureAwait(false);
                    if (recheckStatus == L2ProbeStatus.Hit)
                    {
                        return recheckValue!;
                    }

                    l2Faulted = recheckStatus == L2ProbeStatus.Faulted;
                }

                if (!l2Faulted)
                {
                    Exception? factoryException = null;
                    try
                    {
                        var distResult = await _distributedCache.GetOrCreateAsync(
                            key,
                            async innerCt =>
                            {
                                try
                                {
                                    return await factory(innerCt).ConfigureAwait(false);
                                }
                                catch (Exception ex) when (!IsNonDegradable(ex))
                                {
                                    factoryException = ex;
                                    throw;
                                }
                            },
                            l2Options,
                            ct).ConfigureAwait(false);

                        if (distResult.IsSuccess)
                        {
                            return distResult.Value;
                        }

                        if (distResult.IsFailure)
                        {
                            l2Faulted = true;
                        }
                    }
                    catch (Exception ex) when (!IsNonDegradable(ex) && factoryException is null)
                    {
                        CacheDiagnostics.RecordError(ProviderName, "L2_GET_OR_CREATE_FAILED");
                        l2Faulted = true;
                    }

                    if (factoryException is not null)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(factoryException).Throw();
                    }
                }

                var value = await factory(ct).ConfigureAwait(false);

                if (!l2Faulted)
                {
                    try
                    {
                        await _distributedCache.SetAsync(key, value, l2Options, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!IsNonDegradable(ex))
                    {
                        CacheDiagnostics.RecordError(ProviderName, "L2_SET_FAILED");
                    }
                }

                return value;
            },
            l1Options,
            cancellationToken).ConfigureAwait(false);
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

        var (l1Options, l2Options) = SplitTierOptions(options);

        Result<bool> l2Set;
        try
        {
            l2Set = await _distributedCache.SetAsync(key, value, l2Options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_SET_FAILED");
            l2Set = Result<bool>.Failure(new Error("Cache.L2Unavailable", ex.Message));
        }

        var l1Set = await _localCache.SetAsync(key, value, l1Options, cancellationToken).ConfigureAwait(false);

        return Result<bool>.Success((l1Set.IsSuccess && l1Set.Value) || (l2Set.IsSuccess && l2Set.Value));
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

        var tagList = tags.ToList();
        var (l1Options, l2Options) = SplitTierOptions(options);

        Result<bool> l2Set;
        if (_distributedCache is ITaggedCacheProvider taggedL2)
        {
            try
            {
                l2Set = await taggedL2.SetWithTagsAsync(key, value, tagList, l2Options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsNonDegradable(ex))
            {
                CacheDiagnostics.RecordError(ProviderName, "L2_TAG_SET_FAILED");
                l2Set = Result<bool>.Failure(new Error("Cache.L2Unavailable", ex.Message));
            }
        }
        else
        {
            try
            {
                l2Set = await _distributedCache.SetAsync(key, value, l2Options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsNonDegradable(ex))
            {
                CacheDiagnostics.RecordError(ProviderName, "L2_SET_FAILED");
                l2Set = Result<bool>.Failure(new Error("Cache.L2Unavailable", ex.Message));
            }
        }

        Result<bool> l1Set = _localCache is ITaggedCacheProvider taggedL1
            ? await taggedL1.SetWithTagsAsync(key, value, tagList, l1Options, cancellationToken).ConfigureAwait(false)
            : await _localCache.SetAsync(key, value, l1Options, cancellationToken).ConfigureAwait(false);

        return Result<bool>.Success((l1Set.IsSuccess && l1Set.Value) || (l2Set.IsSuccess && l2Set.Value));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove", ProviderName, key);

        Result<bool> l2Result;
        try
        {
            l2Result = await _distributedCache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_REMOVE_FAILED");
            l2Result = Result<bool>.Failure(new Error("Cache.Hybrid.L2RemovalFailed", $"L2 removal failed for key '{key}': {ex.Message}"));
        }

        var l1Result = await _localCache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);

        if (!_failOpenOnRemoval && l2Result.IsFailure)
        {
            return l2Result;
        }

        return Result<bool>.Success((l1Result.IsSuccess && l1Result.Value) || (l2Result.IsSuccess && l2Result.Value));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_prefix", ProviderName, prefix);

        Result<bool> l2Result;
        try
        {
            l2Result = await _distributedCache.RemoveByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_PREFIX_REMOVE_FAILED");
            l2Result = Result<bool>.Failure(new Error("Cache.Hybrid.L2PrefixRemovalFailed", $"L2 prefix removal failed for prefix '{prefix}': {ex.Message}"));
        }

        var l1Result = await _localCache.RemoveByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);

        if (!_failOpenOnRemoval && l2Result.IsFailure)
        {
            return l2Result;
        }

        return Result<bool>.Success((l1Result.IsSuccess && l1Result.Value) || (l2Result.IsSuccess && l2Result.Value));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("exists", ProviderName, key);

        var l1Exists = await _localCache.ExistsAsync(key, cancellationToken).ConfigureAwait(false);
        if (l1Exists.IsSuccess && l1Exists.Value)
        {
            return l1Exists;
        }

        try
        {
            return await _distributedCache.ExistsAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_EXISTS_FAILED");
            return Result<bool>.Success(false);
        }
    }

    /// <inheritdoc />
    public async Task<Result<IReadOnlyDictionary<string, T>>> GetManyAsync<T>(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get_many", ProviderName, "multiple");

        var keyList = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, T>(StringComparer.Ordinal);

        var l1Result = await _localCache.GetManyAsync<T>(keyList, cancellationToken).ConfigureAwait(false);
        if (l1Result.IsSuccess)
        {
            foreach (var kvp in l1Result.Value)
            {
                result[kvp.Key] = kvp.Value;
            }
        }

        var missingKeys = keyList.Where(k => !result.ContainsKey(k)).ToList();
        if (missingKeys.Count == 0)
        {
            return Result<IReadOnlyDictionary<string, T>>.Success(result);
        }

        Result<IReadOnlyDictionary<string, T>> l2Result;
        try
        {
            l2Result = await _distributedCache.GetManyAsync<T>(missingKeys, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_GET_MANY_FAILED");
            return Result<IReadOnlyDictionary<string, T>>.Success(result);
        }

        if (l2Result.IsSuccess && l2Result.Value.Count > 0)
        {
            var itemsToPopulateL1 = new List<KeyValuePair<string, T>>(l2Result.Value.Count);
            foreach (var kvp in l2Result.Value)
            {
                result[kvp.Key] = kvp.Value;
                itemsToPopulateL1.Add(kvp);
            }

            await _localCache.SetManyAsync(itemsToPopulateL1, _promotionOptions, cancellationToken).ConfigureAwait(false);
        }

        return Result<IReadOnlyDictionary<string, T>>.Success(result);
    }

    /// <inheritdoc />
    public async Task<Result<bool>> SetManyAsync<T>(
        IEnumerable<KeyValuePair<string, T>> items,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set_many", ProviderName, "multiple");

        var itemList = items.ToList();
        var (l1Options, l2Options) = SplitTierOptions(options);

        Result<bool> l2Set;
        try
        {
            l2Set = await _distributedCache.SetManyAsync(itemList, l2Options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_SET_MANY_FAILED");
            l2Set = Result<bool>.Failure(new Error("Cache.L2Unavailable", ex.Message));
        }

        var l1Set = await _localCache.SetManyAsync(itemList, l1Options, cancellationToken).ConfigureAwait(false);

        return Result<bool>.Success((l1Set.IsSuccess && l1Set.Value) || (l2Set.IsSuccess && l2Set.Value));
    }

    /// <inheritdoc />
    public async Task<Result<long>> RemoveManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_many", ProviderName, "multiple");

        var distinctKeys = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList();
        if (distinctKeys.Count == 0)
        {
            return Result<long>.Success(0);
        }

        var l1RemovedKeys = new List<string>();
        var remainingKeys = new List<string>();

        foreach (var key in distinctKeys)
        {
            var l1Rem = await _localCache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            if (l1Rem.IsSuccess && l1Rem.Value)
            {
                l1RemovedKeys.Add(key);
            }
            else
            {
                remainingKeys.Add(key);
            }
        }

        Result<long> l2Result = Result<long>.Success(0);
        long l2AdditionalRemoved = 0;
        try
        {
            if (l1RemovedKeys.Count > 0)
            {
                l2Result = await _distributedCache.RemoveManyAsync(l1RemovedKeys, cancellationToken).ConfigureAwait(false);
            }

            if (!l2Result.IsFailure && remainingKeys.Count > 0)
            {
                l2Result = await _distributedCache.RemoveManyAsync(remainingKeys, cancellationToken).ConfigureAwait(false);
                if (l2Result.IsSuccess)
                {
                    l2AdditionalRemoved = Math.Clamp(l2Result.Value, 0, remainingKeys.Count);
                }
            }
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_REMOVE_MANY_FAILED");
            l2Result = Result<long>.Failure(new Error("Cache.Hybrid.L2RemovalFailed", $"L2 bulk removal failed: {ex.Message}"));
        }

        if (!_failOpenOnRemoval && l2Result.IsFailure)
        {
            return l2Result;
        }

        return Result<long>.Success(l1RemovedKeys.Count + l2AdditionalRemoved);
    }

    /// <inheritdoc />
    public async Task<Result<bool>> ExpireAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("expire", ProviderName, key);

        Result<bool> l2Result = Result<bool>.Success(false);
        try
        {
            l2Result = await _distributedCache.ExpireAsync(key, timeToLive, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_EXPIRE_FAILED");
        }

        var l1Result = await _localCache.ExpireAsync(key, timeToLive, cancellationToken).ConfigureAwait(false);
        if (l1Result.IsFailure)
        {
            return l1Result;
        }

        return Result<bool>.Success(l1Result.Value || (l2Result.IsSuccess && l2Result.Value));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("refresh", ProviderName, key);

        Result<bool> l2Result = Result<bool>.Success(false);
        try
        {
            l2Result = await _distributedCache.RefreshAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_REFRESH_FAILED");
        }

        var l1Result = await _localCache.RefreshAsync(key, cancellationToken).ConfigureAwait(false);
        if (l1Result.IsFailure)
        {
            return l1Result;
        }

        return Result<bool>.Success(l1Result.Value || (l2Result.IsSuccess && l2Result.Value));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_tag", ProviderName, tag);

        var l1Tagged = _localCache as ITaggedCacheProvider;
        var l2Tagged = _distributedCache as ITaggedCacheProvider;
        if (l1Tagged is null && l2Tagged is null)
        {
            return Result<bool>.Failure(new Error(
                "Cache.TagsNotSupported",
                "Neither L1 nor L2 cache provider implements ITaggedCacheProvider."));
        }

        Result<bool> l2Result = Result<bool>.Success(false);
        if (l2Tagged is not null)
        {
            try
            {
                l2Result = await l2Tagged.RemoveByTagAsync(tag, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsNonDegradable(ex))
            {
                CacheDiagnostics.RecordError(ProviderName, "L2_TAG_REMOVE_FAILED");
                l2Result = Result<bool>.Failure(new Error("Cache.Hybrid.L2TagRemovalFailed", $"L2 tag removal failed for tag '{tag}': {ex.Message}"));
            }
        }

        Result<bool> l1Result = l1Tagged is not null
            ? await l1Tagged.RemoveByTagAsync(tag, cancellationToken).ConfigureAwait(false)
            : Result<bool>.Success(false);

        if (!_failOpenOnRemoval && l2Result.IsFailure)
        {
            return l2Result;
        }

        return Result<bool>.Success((l1Result.IsSuccess && l1Result.Value) || (l2Result.IsSuccess && l2Result.Value));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_tags", ProviderName, "multiple");

        var allSucceeded = true;
        foreach (var tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            var result = await RemoveByTagAsync(tag, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                allSucceeded = false;
            }
        }

        return Result<bool>.Success(allSucceeded);
    }

    private async Task<(bool Hit, T? Value)> TryReadL1Async<T>(string key, CancellationToken cancellationToken)
    {
        var l1Result = await _localCache.GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
        if (l1Result.IsSuccess && IsNonDefaultValue(l1Result.Value))
        {
            return (true, l1Result.Value);
        }

        var l1Exists = await _localCache.ExistsAsync(key, cancellationToken).ConfigureAwait(false);
        if (l1Exists.IsSuccess && l1Exists.Value)
        {
            var l1Reread = await _localCache.GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
            return (true, l1Reread.IsSuccess ? l1Reread.Value : l1Result.Value);
        }

        return (false, default);
    }

    private enum L2ProbeStatus
    {
        Miss,
        Hit,
        Faulted,
    }

    private async Task<(L2ProbeStatus Status, T? Value)> TryReadL2Async<T>(string key, CancellationToken cancellationToken)
    {
        Result<T?> l2Result;
        try
        {
            l2Result = await _distributedCache.GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_GET_FAILED");
            return (L2ProbeStatus.Faulted, default);
        }

        if (l2Result.IsFailure)
        {
            CacheDiagnostics.RecordError(ProviderName, l2Result.Error.Code);
            return (L2ProbeStatus.Faulted, default);
        }

        if (IsNonDefaultValue(l2Result.Value))
        {
            return (L2ProbeStatus.Hit, l2Result.Value);
        }

        Result<bool> l2Exists;
        try
        {
            l2Exists = await _distributedCache.ExistsAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsNonDegradable(ex))
        {
            CacheDiagnostics.RecordError(ProviderName, "L2_EXISTS_FAILED");
            return (L2ProbeStatus.Faulted, default);
        }

        if (l2Exists.IsFailure)
        {
            CacheDiagnostics.RecordError(ProviderName, l2Exists.Error.Code);
            return (L2ProbeStatus.Faulted, default);
        }

        if (l2Exists.IsSuccess && l2Exists.Value)
        {
            try
            {
                var l2Reread = await _distributedCache.GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
                return (L2ProbeStatus.Hit, l2Reread.IsSuccess ? l2Reread.Value : default);
            }
            catch (Exception ex) when (!IsNonDegradable(ex))
            {
                return (L2ProbeStatus.Hit, default);
            }
        }

        return (L2ProbeStatus.Miss, default);
    }

    private static bool IsNonDegradable(Exception ex) =>
        ex is OperationCanceledException or ArgumentException;

    private static (CacheEntryOptions? L1, CacheEntryOptions? L2) SplitTierOptions(CacheEntryOptions? options)
    {
        if (options is not HybridCacheEntryOptions hybrid)
        {
            return (options, options);
        }

        var l1 = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = hybrid.LocalCacheDuration ?? hybrid.AbsoluteExpirationRelativeToNow,
            SlidingExpiration = hybrid.SlidingExpiration,
            FailSafeMaxStale = hybrid.FailSafeMaxStale,
            Tags = hybrid.Tags
        };

        var l2 = new CacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = hybrid.DistributedCacheDuration ?? hybrid.AbsoluteExpirationRelativeToNow,
            SlidingExpiration = hybrid.SlidingExpiration,
            FailSafeMaxStale = hybrid.FailSafeMaxStale,
            Tags = hybrid.Tags
        };

        return (l1, l2);
    }

    private static bool IsNonDefaultValue<T>(T? value) =>
        !EqualityComparer<T?>.Default.Equals(value, default);
}
