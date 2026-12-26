// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Result;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace EricksonLopez.Caching.Redis;

/// <summary>
/// Provides a Redis-backed L2 cache provider with distributed stampede protection, tag-based eviction,
/// configurable retry loop, and prefix-based invalidation.
/// </summary>
/// <remarks>
/// <para>
/// Thread-safe for concurrent access across multiple threads and application instances.
/// </para>
/// <para>
/// Operations throw <see cref="ObjectDisposedException"/> after disposal, and reject keys using reserved
/// internal prefixes (<c>tag:</c>) or suffixes (<c>:__lock</c>, <c>:__tags</c>, <c>:__sliding</c>)
/// with <see cref="ArgumentException"/>.
/// </para>
/// </remarks>
public sealed class RedisCacheProvider : ITaggedCacheProvider, IDisposable, IAsyncDisposable
{
    private const string ProviderName = "redis";

    private const string UnlockLuaScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            return redis.call('DEL', KEYS[1])
        else
            return 0
        end
        """;

    private const int MaxSlidingMetadataEntries = 4096;
    private const string SlidingValuePrefix = "sliding_ms:";
    private const string SlidingAbsTicksMarker = ";abs_ticks:";

    private const string PrefixDeletionLuaScript = """
        local cursor = '0'
        local deleted = 0
        repeat
            local result = redis.call('SCAN', cursor, 'MATCH', ARGV[1] .. '*', 'COUNT', 250)
            cursor = result[1]
            local keys = result[2]
            for i = 1, #keys do
                local k = keys[i]
                if string.sub(k, -7) ~= ':__lock'
                    and string.sub(k, -7) ~= ':__tags'
                    and string.sub(k, -10) ~= ':__sliding'
                    and redis.call('TYPE', k)['ok'] == 'string' then
                    deleted = deleted + redis.call('UNLINK', k)
                    redis.call('UNLINK', k .. ':__sliding', k .. ':__tags')
                end
            end
        until cursor == '0'
        return deleted
        """;

    private const string TagDeletionLuaScript = """
        local members = redis.call('SMEMBERS', KEYS[1])
        local deleted = 0
        for i = 1, #members do
            local k = members[i]
            if ARGV[1] == nil or redis.call('SISMEMBER', k .. ':__tags', ARGV[1]) == 1 then
                deleted = deleted + redis.call('UNLINK', k)
                redis.call('UNLINK', k .. ':__sliding', k .. ':__tags')
            end
        end
        redis.call('DEL', KEYS[1])
        return deleted
        """;

    private readonly IConnectionMultiplexer _connection;
    private readonly ILogger<RedisCacheProvider> _logger;
    private readonly RedisCacheOptions _options;
    private readonly string? _instancePrefix;
    private readonly ICacheSerializer _serializer;
    private readonly bool _ownsConnection;
    private readonly TimeProvider _timeProvider;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LockHolder> _localLocks = new(StringComparer.Ordinal);
    private readonly Lock _localLocksSync = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SlidingEntry> _slidingKeys = new(StringComparer.Ordinal);
    private long _nextSlidingPruneTicks;
    private volatile bool _disposed;

    private readonly record struct SlidingEntry(TimeSpan Window, DateTimeOffset ExpiresAt, DateTimeOffset? AbsoluteDeadlineUtc);

    private sealed class LockHolder : IDisposable
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount = 1;
        public int CompletedAttempts;
        public bool HasPayload;
        public RedisValue SerializedPayload;

        public void Dispose() => Semaphore.Dispose();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisCacheProvider"/> class using an externally managed connection multiplexer.
    /// </summary>
    /// <param name="connection">An existing Redis connection multiplexer. Cannot be <see langword="null"/>.</param>
    /// <param name="options">Redis cache configuration options. Cannot be <see langword="null"/>.</param>
    /// <param name="logger">Logger instance. Cannot be <see langword="null"/>.</param>
    /// <param name="serializer">Optional custom serializer. Defaults to <see cref="SystemTextJsonCacheSerializer.Default"/>.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="connection"/>, <paramref name="options"/>, or <paramref name="logger"/> is <see langword="null"/>.
    /// </exception>
    public RedisCacheProvider(
        IConnectionMultiplexer connection,
        IOptions<RedisCacheOptions> options,
        ILogger<RedisCacheProvider> logger,
        ICacheSerializer? serializer = null)
        : this(connection, options, logger, serializer, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisCacheProvider"/> class using an externally managed connection multiplexer and custom time provider.
    /// </summary>
    /// <param name="connection">An existing Redis connection multiplexer. Cannot be <see langword="null"/>.</param>
    /// <param name="options">Redis cache configuration options. Cannot be <see langword="null"/>.</param>
    /// <param name="logger">Logger instance. Cannot be <see langword="null"/>.</param>
    /// <param name="serializer">Custom serializer, or <see langword="null"/> to resolve from options.</param>
    /// <param name="timeProvider">Optional time provider for time-dependent operations. Defaults to <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="connection"/>, <paramref name="options"/> (or its <see cref="IOptions{TOptions}.Value"/>),
    /// or <paramref name="logger"/> is <see langword="null"/>.
    /// </exception>
    public RedisCacheProvider(
        IConnectionMultiplexer connection,
        IOptions<RedisCacheOptions> options,
        ILogger<RedisCacheProvider> logger,
        ICacheSerializer? serializer,
        TimeProvider? timeProvider)
        : this(
            connection ?? throw new ArgumentNullException(nameof(connection)),
            options?.Value ?? throw new ArgumentNullException(nameof(options)),
            logger ?? throw new ArgumentNullException(nameof(logger)),
            ownsConnection: false,
            serializer,
            timeProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance that owns and manages its own connection.
    /// </summary>
    internal RedisCacheProvider(
        IConnectionMultiplexer connection,
        RedisCacheOptions options,
        ILogger<RedisCacheProvider> logger,
        bool ownsConnection,
        ICacheSerializer? serializer = null,
        TimeProvider? timeProvider = null)
    {
        _connection = connection;
        _logger = logger;
        _options = options;
        _instancePrefix = NormalizeInstancePrefix(_options.InstanceName);
        _serializer = serializer ?? ResolveConfiguredSerializer(_options);
        _ownsConnection = ownsConnection;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private static string? NormalizeInstancePrefix(string? instanceName)
    {
        if (string.IsNullOrEmpty(instanceName))
        {
            return null;
        }

        var trimmed = instanceName.TrimEnd(':');
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static ICacheSerializer ResolveConfiguredSerializer(RedisCacheOptions options)
    {
        if (options.Serializer is not null)
        {
            return options.Serializer;
        }

        if (options.JsonSerializerContext is not null)
        {
            return new SystemTextJsonCacheSerializer(options.JsonSerializerContext);
        }

        return SystemTextJsonCacheSerializer.Default;
    }

    private async Task<(bool IsHit, Result<T?> Result)> TryGetInternalAsync<T>(string key, CancellationToken cancellationToken)
    {
        var fullKey = BuildKey(key);
        PruneExpiredSlidingKeys(_timeProvider.GetUtcNow());

        var execResult = await ExecuteWithRetryAsync<(bool IsHit, Result<T?> Result)>(
            nameof(GetAsync),
            async db =>
            {
                var value = await db.StringGetAsync(fullKey).ConfigureAwait(false);

                if (value.IsNull)
                {
                    _slidingKeys.TryRemove(fullKey, out _);
                    CacheDiagnostics.RecordMiss(ProviderName, nameof(GetAsync));
                    return Result<(bool IsHit, Result<T?> Result)>.Success((false, Result<T?>.Success(default)));
                }

                try
                {
                    var deserialized = DeserializePayload<T>(value);
                    await RefreshSlidingIfApplicableAsync(db, fullKey).ConfigureAwait(false);
                    CacheDiagnostics.RecordHit(ProviderName, nameof(GetAsync));
                    return Result<(bool IsHit, Result<T?> Result)>.Success((true, Result<T?>.Success(deserialized)));
                }
                catch (Exception ex) when (ex is not RedisException and not TimeoutException and not OperationCanceledException)
                {
                    Log.GetFailed(_logger, key, ex);
                    CacheDiagnostics.RecordError(ProviderName, "DESERIALIZATION_FAILED");
                    return Result<(bool IsHit, Result<T?> Result)>.Success((false, Result<T?>.Failure(CacheErrors.DeserializationFailed(key, ex.Message))));
                }
            },
            ex => Log.GetFailed(_logger, key, ex),
            cancellationToken).ConfigureAwait(false);

        if (execResult.IsSuccess)
        {
            return execResult.Value;
        }

        if (_options.FailOpen)
        {
            CacheDiagnostics.RecordError(ProviderName, "FAIL_OPEN_MISS");
            return (false, Result<T?>.Success(default));
        }

        return (false, Result<T?>.Failure(execResult.Error));
    }

    /// <inheritdoc/>
    public async Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get", ProviderName, key);

        var (_, result) = await TryGetInternalAsync<T>(key, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Result<T>> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get_or_create", ProviderName, key);

        // 1. Fast-path cache read (including cached null) without local lock contention
        var (cachedHit, cachedResult) = await TryGetInternalAsync<T>(key, cancellationToken).ConfigureAwait(false);
        if (cachedHit)
        {
            return Result<T>.Success(cachedResult.Value!);
        }

        // 2. Coalesce concurrent in-process callers on _localLocks so at most one local leader
        // negotiates Redis SETNX / spin-wait or executes fallback factory during a Redis outage.
        LockHolder lockHolder;
        lock (_localLocksSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_localLocks.TryGetValue(key, out var existing))
            {
                existing.RefCount++;
                lockHolder = existing;
            }
            else
            {
                lockHolder = new LockHolder();
                _localLocks[key] = lockHolder;
            }
        }

        try
        {
            await lockHolder.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (lockHolder.HasPayload)
                {
                    try
                    {
                        var clonedValue = DeserializePayload<T>(lockHolder.SerializedPayload);
                        CacheDiagnostics.RecordStampedePrevented(ProviderName);
                        return Result<T>.Success(clonedValue!);
                    }
                    catch
                    {
                        lockHolder.HasPayload = false;
                    }
                }

                if (lockHolder.CompletedAttempts > 0)
                {
                    var (contendedHit, contendedCached) = await TryGetInternalAsync<T>(key, cancellationToken).ConfigureAwait(false);
                    if (contendedHit)
                    {
                        CacheDiagnostics.RecordStampedePrevented(ProviderName);
                        return Result<T>.Success(contendedCached.Value!);
                    }
                }

                var computedResult = await AcquireDistributedLockOrComputeAsync(key, factory, options, cancellationToken).ConfigureAwait(false);
                if (computedResult.IsSuccess)
                {
                    try
                    {
                        lockHolder.SerializedPayload = SerializePayload(computedResult.Value);
                        lockHolder.HasPayload = true;
                    }
                    catch
                    {
                        lockHolder.HasPayload = false;
                    }
                }

                return computedResult;
            }
            finally
            {
                lockHolder.CompletedAttempts++;
                lockHolder.Semaphore.Release();
            }
        }
        finally
        {
            lock (_localLocksSync)
            {
                lockHolder.RefCount--;
                if (lockHolder.RefCount == 0)
                {
                    _localLocks.TryRemove(key, out _);
                    lockHolder.Dispose();
                }
            }
        }
    }

    private async Task<Result<T>> AcquireDistributedLockOrComputeAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options,
        CancellationToken cancellationToken)
    {
        var lockKey = BuildLockKey(key);
        var lockToken = Guid.CreateVersion7().ToString("N");

        IDatabase db;
        bool lockAcquired;
        try
        {
            db = GetDatabase();
            lockAcquired = await db.StringSetAsync(lockKey, lockToken, _options.LockTimeout, When.NotExists).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Log.GetFailed(_logger, key, ex);
            return await ExecuteFactoryAndCacheAsync(key, factory, options, cancellationToken).ConfigureAwait(false);
        }

        if (lockAcquired)
        {
            Log.LockAcquired(_logger, key);
            try
            {
                var (doubleHit, doubleCheck) = await TryGetInternalAsync<T>(key, cancellationToken).ConfigureAwait(false);
                if (doubleHit)
                {
                    CacheDiagnostics.RecordStampedePrevented(ProviderName);
                    return Result<T>.Success(doubleCheck.Value!);
                }

                return await ExecuteFactoryAndCacheAsync(key, factory, options, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await db.ScriptEvaluateAsync(UnlockLuaScript, keys: [lockKey], values: [lockToken]).ConfigureAwait(false);
                    Log.LockReleased(_logger, key);
                }
                catch (Exception ex) when (ex is RedisException or TimeoutException)
                {
                    Log.DeleteFailed(_logger, lockKey, ex);
                }
            }
        }

        // Spin-wait polling if another cluster instance holds the distributed lock
        Log.LockWait(_logger, key);
        var waitStart = _timeProvider.GetUtcNow();
        while (_timeProvider.GetUtcNow() - waitStart < _options.MaxLockWaitTime)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pollDelay = ComputeLockPollDelay(_options.LockRetryInterval, Random.Shared.NextDouble());
            await Task.Delay(pollDelay, _timeProvider, cancellationToken).ConfigureAwait(false);

            var (spinHit, spinCheck) = await TryGetInternalAsync<T>(key, cancellationToken).ConfigureAwait(false);
            if (spinHit)
            {
                CacheDiagnostics.RecordStampedePrevented(ProviderName);
                return Result<T>.Success(spinCheck.Value!);
            }

            try
            {
                if (await db.StringSetAsync(lockKey, lockToken, _options.LockTimeout, When.NotExists).ConfigureAwait(false))
                {
                    Log.LockAcquired(_logger, key);
                    try
                    {
                        var (recheckHit, recheck) = await TryGetInternalAsync<T>(key, cancellationToken).ConfigureAwait(false);
                        if (recheckHit)
                        {
                            CacheDiagnostics.RecordStampedePrevented(ProviderName);
                            return Result<T>.Success(recheck.Value!);
                        }

                        return await ExecuteFactoryAndCacheAsync(key, factory, options, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        try
                        {
                            await db.ScriptEvaluateAsync(UnlockLuaScript, keys: [lockKey], values: [lockToken]).ConfigureAwait(false);
                            Log.LockReleased(_logger, key);
                        }
                        catch (Exception ex) when (ex is RedisException or TimeoutException)
                        {
                            Log.DeleteFailed(_logger, lockKey, ex);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Continue spin-waiting on transient lock check errors
            }
        }

        var (timeoutHit, timeoutCached) = await TryGetInternalAsync<T>(key, cancellationToken).ConfigureAwait(false);
        if (timeoutHit)
        {
            CacheDiagnostics.RecordStampedePrevented(ProviderName);
            return Result<T>.Success(timeoutCached.Value!);
        }

        return await ExecuteFactoryAndCacheAsync(key, factory, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> SetAsync<T>(
        string key,
        T value,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set", ProviderName, key);

        var fullKey = BuildKey(key);
        RedisValue serialized;
        try
        {
            serialized = SerializePayload(value);
        }
        catch (Exception ex)
        {
            Log.SetFailed(_logger, key, ex);
            CacheDiagnostics.RecordError(ProviderName, "SERIALIZATION_FAILED");
            return Result<bool>.Failure(CacheErrors.SerializationFailed(key, ex.Message));
        }

        var expiry = ResolveExpiry(options);

        return await ExecuteWithRetryAsync<bool>(
            nameof(SetAsync),
            async db =>
            {
                var result = await db.StringSetAsync(fullKey, serialized, expiry, false, When.Always, CommandFlags.None).ConfigureAwait(false);

                if (result)
                {
                    // DEF-03: Manage bounded local sliding metadata and distributed sliding companion key
                    var slidingKey = BuildSlidingKey(fullKey);
                    if (options?.SlidingExpiration.HasValue == true)
                    {
                        var sliding = options.SlidingExpiration.Value;
                        var effectiveAbs = ResolveEffectiveAbsoluteDuration(options);
                        DateTimeOffset? absDeadline = effectiveAbs.HasValue
                            ? _timeProvider.GetUtcNow().Add(effectiveAbs.Value)
                            : null;
                        TrackSlidingKey(fullKey, sliding, absDeadline);
                        var slidingMsText = sliding.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var slidingPayload = absDeadline.HasValue
                            ? $"{SlidingValuePrefix}{slidingMsText}{SlidingAbsTicksMarker}{absDeadline.Value.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                            : $"{SlidingValuePrefix}{slidingMsText}";
                        await db.StringSetAsync(slidingKey, slidingPayload, expiry, false, When.Always, CommandFlags.None).ConfigureAwait(false);
                    }
                    else
                    {
                        _slidingKeys.TryRemove(fullKey, out _);
                        await db.KeyDeleteAsync(slidingKey).ConfigureAwait(false);
                    }

                    var keyTagsKey = BuildKeyTagsKey(fullKey);
                    var previousTags = await db.SetMembersAsync(keyTagsKey).ConfigureAwait(false);

                    var newTags = options?.Tags?
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .ToHashSet(StringComparer.Ordinal) ?? [];

                    foreach (var prevTag in previousTags)
                    {
                        var prevTagStr = (string?)prevTag;
                        if (prevTagStr != null && !newTags.Contains(prevTagStr))
                        {
                            await db.SetRemoveAsync(BuildTagKey(prevTagStr), fullKey).ConfigureAwait(false);
                        }
                    }

                    if (newTags.Count > 0)
                    {
                        var tagRedisValues = new RedisValue[newTags.Count];
                        var idx = 0;
                        var newTagExpiry = expiry.Add(TimeSpan.FromHours(1));
                        foreach (var tag in newTags)
                        {
                            tagRedisValues[idx++] = tag;
                            var tagKey = BuildTagKey(tag);
                            var tagExistedBefore = await db.KeyExistsAsync(tagKey).ConfigureAwait(false);
                            await db.SetAddAsync(tagKey, fullKey).ConfigureAwait(false);

                            // DEF-08: Do not truncate existing longer or permanent (PTTL == -1) tag set TTL
                            var tagKeyTtl = await db.KeyTimeToLiveAsync(tagKey).ConfigureAwait(false);
                            if (tagKeyTtl.HasValue)
                            {
                                if (newTagExpiry > tagKeyTtl.Value)
                                {
                                    await db.KeyExpireAsync(tagKey, newTagExpiry).ConfigureAwait(false);
                                }
                            }
                            else if (!tagExistedBefore)
                            {
                                await db.KeyExpireAsync(tagKey, newTagExpiry).ConfigureAwait(false);
                            }
                        }

                        await db.KeyDeleteAsync(keyTagsKey).ConfigureAwait(false);
                        await db.SetAddAsync(keyTagsKey, tagRedisValues).ConfigureAwait(false);
                        await db.KeyExpireAsync(keyTagsKey, newTagExpiry).ConfigureAwait(false);
                    }
                    else if (previousTags.Length > 0)
                    {
                        await db.KeyDeleteAsync(keyTagsKey).ConfigureAwait(false);
                    }
                }

                return Result<bool>.Success(result);
            },
            ex => Log.SetFailed(_logger, key, ex),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> SetWithTagsAsync<T>(
        string key,
        T value,
        IEnumerable<string> tags,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(tags);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set_with_tags", ProviderName, key);

        var tagList = (options?.Tags ?? [])
            .Concat(tags)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // DEF-02: Create a new options instance instead of mutating caller's options.Tags
        var mergedOptions = options is HybridCacheEntryOptions hybrid
            ? new HybridCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = hybrid.AbsoluteExpirationRelativeToNow,
                SlidingExpiration = hybrid.SlidingExpiration,
                FailSafeMaxStale = hybrid.FailSafeMaxStale,
                LocalCacheDuration = hybrid.LocalCacheDuration,
                DistributedCacheDuration = hybrid.DistributedCacheDuration,
                Tags = tagList
            }
            : new CacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = options?.AbsoluteExpirationRelativeToNow,
                SlidingExpiration = options?.SlidingExpiration,
                FailSafeMaxStale = options?.FailSafeMaxStale,
                Tags = tagList
            };

        return await SetAsync(key, value, mergedOptions, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove", ProviderName, key);

        var fullKey = BuildKey(key);
        return await ExecuteWithRetryAsync<bool>(
            nameof(RemoveAsync),
            async db =>
            {
                _slidingKeys.TryRemove(fullKey, out _);
                var slidingKey = BuildSlidingKey(fullKey);
                await db.KeyDeleteAsync(slidingKey).ConfigureAwait(false);

                var keyTagsKey = BuildKeyTagsKey(fullKey);
                var previousTags = await db.SetMembersAsync(keyTagsKey).ConfigureAwait(false);
                if (previousTags.Length > 0)
                {
                    foreach (var prevTag in previousTags)
                    {
                        var prevTagStr = (string?)prevTag;
                        if (prevTagStr != null)
                        {
                            await db.SetRemoveAsync(BuildTagKey(prevTagStr), fullKey).ConfigureAwait(false);
                        }
                    }
                    await db.KeyDeleteAsync(keyTagsKey).ConfigureAwait(false);
                }

                var result = await db.KeyDeleteAsync(fullKey).ConfigureAwait(false);
                if (result)
                {
                    CacheDiagnostics.RecordEviction(ProviderName, "explicit");
                }
                return Result<bool>.Success(result);
            },
            ex => Log.DeleteFailed(_logger, key, ex),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_prefix", ProviderName, prefix);

        var rawFullPrefix = BuildKey(prefix);
        var fullPrefix = EscapeRedisGlobPattern(rawFullPrefix);
        return await ExecuteWithRetryAsync<bool>(
            nameof(RemoveByPrefixAsync),
            async db =>
            {
                foreach (var sk in _slidingKeys.Keys)
                {
                    if (sk.StartsWith(rawFullPrefix, StringComparison.Ordinal))
                    {
                        _slidingKeys.TryRemove(sk, out _);
                    }
                }

                long count;
                var endpoints = _connection.GetEndPoints();
                if (endpoints is { Length: > 1 })
                {
                    count = await DeleteByPrefixAcrossEndpointsAsync(db, endpoints, fullPrefix, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var result = await db.ScriptEvaluateAsync(PrefixDeletionLuaScript, values: [fullPrefix]).ConfigureAwait(false);
                    count = (long)result;
                }

                Log.PrefixDeletionCompleted(_logger, count, prefix);
                CacheDiagnostics.RecordEviction(ProviderName, "prefix", count);
                return Result<bool>.Success(true);
            },
            ex => Log.PrefixDeletionFailed(_logger, prefix, ex),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("exists", ProviderName, key);

        var fullKey = BuildKey(key);
        var execResult = await ExecuteWithRetryAsync<bool>(
            nameof(ExistsAsync),
            async db =>
            {
                var exists = await db.KeyExistsAsync(fullKey).ConfigureAwait(false);
                return Result<bool>.Success(exists);
            },
            ex => Log.GetFailed(_logger, key, ex),
            cancellationToken).ConfigureAwait(false);

        if (execResult.IsSuccess)
        {
            return execResult;
        }

        if (_options.FailOpen)
        {
            CacheDiagnostics.RecordError(ProviderName, "FAIL_OPEN_EXISTS");
            return Result<bool>.Success(false);
        }

        return execResult;
    }

    /// <inheritdoc/>
    public async Task<Result<IReadOnlyDictionary<string, T>>> GetManyAsync<T>(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get_many", ProviderName, "multiple");

        var keyList = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
        if (keyList.Count == 0)
        {
            return Result<IReadOnlyDictionary<string, T>>.Success(new Dictionary<string, T>(StringComparer.Ordinal));
        }

        foreach (var k in keyList)
        {
            ValidateKey(k);
        }

        PruneExpiredSlidingKeys(_timeProvider.GetUtcNow());

        var redisKeys = new RedisKey[keyList.Count];
        for (var i = 0; i < keyList.Count; i++)
        {
            redisKeys[i] = BuildKey(keyList[i]);
        }

        var execResult = await ExecuteWithRetryAsync<IReadOnlyDictionary<string, T>>(
            nameof(GetManyAsync),
            async db =>
            {
                var values = await db.StringGetAsync(redisKeys).ConfigureAwait(false);
                var dict = new Dictionary<string, T>(StringComparer.Ordinal);

                for (var i = 0; i < keyList.Count; i++)
                {
                    var fullKey = redisKeys[i].ToString();
                    var val = values[i];
                    if (val.IsNull)
                    {
                        _slidingKeys.TryRemove(fullKey, out _);
                        CacheDiagnostics.RecordMiss(ProviderName, nameof(GetManyAsync));
                        continue;
                    }

                    try
                    {
                        var deserialized = DeserializePayload<T>(val);
                        await RefreshSlidingIfApplicableAsync(db, fullKey).ConfigureAwait(false);
                        dict[keyList[i]] = deserialized!;
                        CacheDiagnostics.RecordHit(ProviderName, nameof(GetManyAsync));
                    }
                    catch (Exception ex) when (ex is not RedisException and not TimeoutException and not OperationCanceledException)
                    {
                        Log.GetFailed(_logger, keyList[i], ex);
                        CacheDiagnostics.RecordError(ProviderName, "DESERIALIZATION_FAILED");
                        return Result<IReadOnlyDictionary<string, T>>.Failure(CacheErrors.DeserializationFailed(keyList[i], ex.Message));
                    }
                }

                return Result<IReadOnlyDictionary<string, T>>.Success(dict);
            },
            ex => Log.GetFailed(_logger, "multiple", ex),
            cancellationToken).ConfigureAwait(false);

        if (execResult.IsSuccess)
        {
            return execResult;
        }

        if (_options.FailOpen)
        {
            CacheDiagnostics.RecordError(ProviderName, "FAIL_OPEN_MISS");
            return Result<IReadOnlyDictionary<string, T>>.Success(new Dictionary<string, T>(StringComparer.Ordinal));
        }

        return execResult;
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> SetManyAsync<T>(
        IEnumerable<KeyValuePair<string, T>> items,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set_many", ProviderName, "multiple");

        var itemList = items.ToList();
        foreach (var kvp in itemList)
        {
            ValidateKey(kvp.Key);
        }

        var allSuccess = true;
        foreach (var kvp in itemList)
        {
            var res = await SetAsync(kvp.Key, kvp.Value, options, cancellationToken).ConfigureAwait(false);
            if (res.IsFailure || !res.Value)
            {
                allSuccess = false;
            }
        }

        return Result<bool>.Success(allSuccess);
    }

    /// <inheritdoc/>
    public async Task<Result<long>> RemoveManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_many", ProviderName, "multiple");

        var keyList = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList();
        if (keyList.Count == 0)
        {
            return Result<long>.Success(0);
        }

        foreach (var k in keyList)
        {
            ValidateKey(k);
        }

        var redisKeys = new RedisKey[keyList.Count];
        for (var i = 0; i < keyList.Count; i++)
        {
            redisKeys[i] = BuildKey(keyList[i]);
        }

        return await ExecuteWithRetryAsync<long>(
            nameof(RemoveManyAsync),
            async db =>
            {
                foreach (var rk in redisKeys)
                {
                    var fullKey = rk.ToString();
                    _slidingKeys.TryRemove(fullKey, out _);
                    await db.KeyDeleteAsync(BuildSlidingKey(fullKey)).ConfigureAwait(false);

                    var keyTagsKey = BuildKeyTagsKey(fullKey);
                    var previousTags = await db.SetMembersAsync(keyTagsKey).ConfigureAwait(false);
                    if (previousTags.Length > 0)
                    {
                        foreach (var prevTag in previousTags)
                        {
                            var prevTagStr = (string?)prevTag;
                            if (prevTagStr != null)
                            {
                                await db.SetRemoveAsync(BuildTagKey(prevTagStr), fullKey).ConfigureAwait(false);
                            }
                        }
                        await db.KeyDeleteAsync(keyTagsKey).ConfigureAwait(false);
                    }
                }

                var deletedCount = await db.KeyDeleteAsync(redisKeys).ConfigureAwait(false);
                CacheDiagnostics.RecordEviction(ProviderName, "explicit_bulk", deletedCount);
                return Result<long>.Success(deletedCount);
            },
            ex => Log.DeleteFailed(_logger, "multiple", ex),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> ExpireAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        if (timeToLive <= TimeSpan.Zero || timeToLive > CacheEntryOptions.MaxAllowedDuration)
        {
            return Result<bool>.Failure(new Error(
                "Cache.InvalidTimeToLive",
                $"TimeToLive must be strictly positive and cannot exceed {CacheEntryOptions.MaxAllowedDuration.TotalDays} days."));
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("expire", ProviderName, key);

        var fullKey = BuildKey(key);
        return await ExecuteWithRetryAsync<bool>(
            nameof(ExpireAsync),
            async db =>
            {
                _slidingKeys.TryRemove(fullKey, out _);
                await db.KeyDeleteAsync(BuildSlidingKey(fullKey)).ConfigureAwait(false);
                var result = await db.KeyExpireAsync(fullKey, timeToLive).ConfigureAwait(false);
                return Result<bool>.Success(result);
            },
            ex => Log.SetFailed(_logger, key, ex),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateKey(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("refresh", ProviderName, key);

        var fullKey = BuildKey(key);
        return await ExecuteWithRetryAsync<bool>(
            nameof(RefreshAsync),
            async db =>
            {
                var slidingRefresh = await ResolveEffectiveSlidingRefreshAsync(db, fullKey).ConfigureAwait(false);
                if (slidingRefresh.HasValue)
                {
                    var (window, absDeadline, effectiveTtl) = slidingRefresh.Value;
                    var result = await db.KeyExpireAsync(fullKey, effectiveTtl).ConfigureAwait(false);
                    if (result)
                    {
                        TrackSlidingKey(fullKey, window, absDeadline);
                        await db.KeyExpireAsync(BuildSlidingKey(fullKey), effectiveTtl).ConfigureAwait(false);
                        await ExtendAssociatedTagExpirationsAsync(db, fullKey, effectiveTtl).ConfigureAwait(false);
                    }

                    return Result<bool>.Success(result);
                }

                var exists = await db.KeyExistsAsync(fullKey).ConfigureAwait(false);
                return Result<bool>.Success(exists);
            },
            ex => Log.SetFailed(_logger, key, ex),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_tag", ProviderName, tag);

        var tagKey = BuildTagKey(tag);
        return await ExecuteWithRetryAsync<bool>(
            nameof(RemoveByTagAsync),
            async db =>
            {
                PruneExpiredSlidingKeys(_timeProvider.GetUtcNow());
                long count;
                var endpoints = _connection.GetEndPoints();
                if (endpoints is { Length: > 1 })
                {
                    count = await DeleteByTagClusterSafeAsync(db, tagKey, tag).ConfigureAwait(false);
                }
                else
                {
                    var result = await db.ScriptEvaluateAsync(TagDeletionLuaScript, keys: [tagKey], values: [tag]).ConfigureAwait(false);
                    count = (long)result;
                }

                Log.TagDeletionCompleted(_logger, count, tag);
                CacheDiagnostics.RecordEviction(ProviderName, "tag", count);
                return Result<bool>.Success(count > 0);
            },
            ex => Log.TagDeletionFailed(_logger, tag, ex),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Result<bool>> RemoveByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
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

    /// <summary>
    /// Releases local lock and sliding-expiration tracking state and, when owned by this instance,
    /// disposes the underlying <see cref="IConnectionMultiplexer"/>.
    /// </summary>
    public void Dispose()
    {
        DisposeLocalState();

        if (_ownsConnection)
        {
            _connection.Dispose();
        }
    }

    /// <summary>
    /// Asynchronously releases local lock and sliding-expiration tracking state and, when owned by this instance,
    /// disposes the underlying <see cref="IConnectionMultiplexer"/>.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous disposal operation.</returns>
    public async ValueTask DisposeAsync()
    {
        DisposeLocalState();

        if (_ownsConnection)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void DisposeLocalState()
    {
        lock (_localLocksSync)
        {
            _disposed = true;
            foreach (var kvp in _localLocks)
            {
                if (kvp.Value.RefCount == 0)
                {
                    _localLocks.TryRemove(kvp.Key, out _);
                    kvp.Value.Dispose();
                }
            }
        }

        _slidingKeys.Clear();
    }

    private void TrackSlidingKey(string fullKey, TimeSpan window, DateTimeOffset? absoluteDeadlineUtc)
    {
        var now = _timeProvider.GetUtcNow();
        PruneExpiredSlidingKeys(now, force: _slidingKeys.Count >= MaxSlidingMetadataEntries);

        if (!_slidingKeys.ContainsKey(fullKey) && _slidingKeys.Count >= MaxSlidingMetadataEntries)
        {
            string? oldestKey = null;
            var oldestExpiry = DateTimeOffset.MaxValue;
            foreach (var kvp in _slidingKeys)
            {
                if (kvp.Value.ExpiresAt < oldestExpiry)
                {
                    oldestExpiry = kvp.Value.ExpiresAt;
                    oldestKey = kvp.Key;
                }
            }

            if (oldestKey is not null)
            {
                _slidingKeys.TryRemove(oldestKey, out _);
            }
        }

        var nextExpiry = now.Add(window);
        if (absoluteDeadlineUtc.HasValue && absoluteDeadlineUtc.Value < nextExpiry)
        {
            nextExpiry = absoluteDeadlineUtc.Value;
        }

        _slidingKeys[fullKey] = new SlidingEntry(window, nextExpiry, absoluteDeadlineUtc);
    }

    private void PruneExpiredSlidingKeys(DateTimeOffset now, bool force = false)
    {
        if (_slidingKeys.IsEmpty)
        {
            return;
        }

        var nowTicks = now.UtcTicks;
        if (!force && nowTicks < Interlocked.Read(ref _nextSlidingPruneTicks))
        {
            return;
        }

        Interlocked.Exchange(ref _nextSlidingPruneTicks, nowTicks + TimeSpan.FromSeconds(5).Ticks);
        foreach (var kvp in _slidingKeys)
        {
            if (now >= kvp.Value.ExpiresAt)
            {
                _slidingKeys.TryRemove(kvp.Key, out _);
            }
        }
    }

    private async Task<(TimeSpan Window, DateTimeOffset? AbsoluteDeadlineUtc, TimeSpan EffectiveTtl)?> ResolveEffectiveSlidingRefreshAsync(
        IDatabase db,
        string fullKey)
    {
        var now = _timeProvider.GetUtcNow();
        var slidingKey = BuildSlidingKey(fullKey);

        // Authoritative distributed check first so cross-node non-sliding overwrites or ExpireAsync clear stale local entries
        if (await db.KeyExistsAsync(slidingKey).ConfigureAwait(false))
        {
            var raw = await db.StringGetAsync(slidingKey).ConfigureAwait(false);
            if (!raw.IsNull)
            {
                var rawStr = raw.ToString();
                if (rawStr.StartsWith(SlidingValuePrefix, StringComparison.Ordinal))
                {
                    var payloadSpan = rawStr.AsSpan(SlidingValuePrefix.Length);
                    var markerIdx = payloadSpan.IndexOf(SlidingAbsTicksMarker.AsSpan(), StringComparison.Ordinal);
                    var msSpan = markerIdx >= 0 ? payloadSpan[..markerIdx] : payloadSpan;
                    DateTimeOffset? absDeadline = null;
                    if (markerIdx >= 0)
                    {
                        var ticksSpan = payloadSpan[(markerIdx + SlidingAbsTicksMarker.Length)..];
                        if (long.TryParse(
                                ticksSpan,
                                System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out var utcTicks) &&
                            utcTicks > 0)
                        {
                            absDeadline = new DateTimeOffset(utcTicks, TimeSpan.Zero);
                        }
                    }

                    if (double.TryParse(
                            msSpan,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var ms) &&
                        ms > 0 &&
                        ms <= CacheEntryOptions.MaxAllowedDuration.TotalMilliseconds)
                    {
                        var window = TimeSpan.FromMilliseconds(ms);
                        var effectiveTtl = ComputeCappedSlidingTtl(window, absDeadline, now);
                        if (!effectiveTtl.HasValue)
                        {
                            _slidingKeys.TryRemove(fullKey, out _);
                            return null;
                        }

                        return (window, absDeadline, effectiveTtl.Value);
                    }
                }
            }
        }

        if (_slidingKeys.TryGetValue(fullKey, out var localEntry))
        {
            // If fullKey exists in Redis while slidingKey does not, sliding expiration was cleared or overwritten
            if (await db.KeyExistsAsync(fullKey).ConfigureAwait(false))
            {
                _slidingKeys.TryRemove(fullKey, out _);
                return null;
            }

            if (now < localEntry.ExpiresAt)
            {
                var effectiveTtl = ComputeCappedSlidingTtl(localEntry.Window, localEntry.AbsoluteDeadlineUtc, now);
                if (effectiveTtl.HasValue)
                {
                    return (localEntry.Window, localEntry.AbsoluteDeadlineUtc, effectiveTtl.Value);
                }
            }

            _slidingKeys.TryRemove(fullKey, out _);
        }

        return null;
    }

    private static TimeSpan? ComputeCappedSlidingTtl(TimeSpan window, DateTimeOffset? absoluteDeadlineUtc, DateTimeOffset now)
    {
        if (!absoluteDeadlineUtc.HasValue)
        {
            return window;
        }

        var remaining = absoluteDeadlineUtc.Value - now;
        if (remaining <= TimeSpan.Zero)
        {
            return null;
        }

        return remaining < window ? remaining : window;
    }

    private async Task RefreshSlidingIfApplicableAsync(IDatabase db, string fullKey)
    {
        var refresh = await ResolveEffectiveSlidingRefreshAsync(db, fullKey).ConfigureAwait(false);
        if (refresh.HasValue)
        {
            var (window, absDeadline, effectiveTtl) = refresh.Value;
            TrackSlidingKey(fullKey, window, absDeadline);
            await db.KeyExpireAsync(fullKey, effectiveTtl).ConfigureAwait(false);
            await db.KeyExpireAsync(BuildSlidingKey(fullKey), effectiveTtl).ConfigureAwait(false);
            await ExtendAssociatedTagExpirationsAsync(db, fullKey, effectiveTtl).ConfigureAwait(false);
        }
    }

    private async Task ExtendAssociatedTagExpirationsAsync(IDatabase db, string fullKey, TimeSpan effectiveTtl)
    {
        var keyTagsKey = BuildKeyTagsKey(fullKey);
        var tags = await db.SetMembersAsync(keyTagsKey).ConfigureAwait(false);
        if (tags.Length == 0)
        {
            return;
        }

        var targetTagTtl = effectiveTtl.Add(TimeSpan.FromHours(1));
        await db.KeyExpireAsync(keyTagsKey, targetTagTtl).ConfigureAwait(false);
        foreach (var tagVal in tags)
        {
            var tagStr = (string?)tagVal;
            if (!string.IsNullOrEmpty(tagStr))
            {
                var tagKey = BuildTagKey(tagStr);
                var existed = await db.KeyExistsAsync(tagKey).ConfigureAwait(false);
                await db.SetAddAsync(tagKey, fullKey).ConfigureAwait(false);
                var currentTtl = await db.KeyTimeToLiveAsync(tagKey).ConfigureAwait(false);
                if (currentTtl.HasValue)
                {
                    if (targetTagTtl > currentTtl.Value)
                    {
                        await db.KeyExpireAsync(tagKey, targetTagTtl).ConfigureAwait(false);
                    }
                }
                else if (!existed)
                {
                    await db.KeyExpireAsync(tagKey, targetTagTtl).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<long> DeleteByPrefixAcrossEndpointsAsync(
        IDatabase db,
        System.Net.EndPoint[] endpoints,
        string escapedFullPrefix,
        CancellationToken cancellationToken)
    {
        long deleted = 0;
        var pattern = $"{escapedFullPrefix}*";
        foreach (var endpoint in endpoints)
        {
            var server = _connection.GetServer(endpoint);
            if (!server.IsConnected || server.IsReplica)
            {
                continue;
            }

            await foreach (var redisKey in server.KeysAsync(database: _options.Database, pattern: pattern, pageSize: 250).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                var keyStr = redisKey.ToString();
                if (keyStr.EndsWith(":__lock", StringComparison.OrdinalIgnoreCase) ||
                    keyStr.EndsWith(":__tags", StringComparison.OrdinalIgnoreCase) ||
                    keyStr.EndsWith(":__sliding", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (await db.KeyDeleteAsync(redisKey).ConfigureAwait(false))
                {
                    deleted++;
                }

                await db.KeyDeleteAsync(BuildSlidingKey(keyStr)).ConfigureAwait(false);
                await db.KeyDeleteAsync(BuildKeyTagsKey(keyStr)).ConfigureAwait(false);
            }
        }

        return deleted;
    }

    private static async Task<long> DeleteByTagClusterSafeAsync(IDatabase db, string tagKey, string tag)
    {
        var members = await db.SetMembersAsync(tagKey).ConfigureAwait(false);
        long deleted = 0;
        foreach (var member in members)
        {
            var memberKey = (string?)member;
            if (string.IsNullOrEmpty(memberKey))
            {
                continue;
            }

            var keyTagsKey = BuildKeyTagsKey(memberKey);
            if (await db.SetContainsAsync(keyTagsKey, tag).ConfigureAwait(false))
            {
                if (await db.KeyDeleteAsync(memberKey).ConfigureAwait(false))
                {
                    deleted++;
                }

                await db.KeyDeleteAsync(BuildSlidingKey(memberKey)).ConfigureAwait(false);
                await db.KeyDeleteAsync(keyTagsKey).ConfigureAwait(false);
            }
        }

        await db.KeyDeleteAsync(tagKey).ConfigureAwait(false);
        return deleted;
    }

    internal static TimeSpan ComputeLockPollDelay(TimeSpan baseInterval, double randomSample)
    {
        var jitterFactor = 0.75 + (randomSample * 0.5);
        return TimeSpan.FromMilliseconds(Math.Max(1.0, baseInterval.TotalMilliseconds * jitterFactor));
    }

    internal static TimeSpan ComputeRetryDelay(TimeSpan baseRetryDelay, int attempt, double randomSample)
    {
        var baseDelayMs = Math.Max(1.0, baseRetryDelay.TotalMilliseconds);
        var maxJitter = Math.Min(baseDelayMs * Math.Pow(2, attempt - 1), 30_000.0);
        return TimeSpan.FromMilliseconds(Math.Max(5.0, randomSample * maxJitter));
    }

    private RedisValue SerializePayload<T>(T value) =>
        _serializer is SystemTextJsonCacheSerializer stj
            ? stj.SerializeToUtf8Bytes(value)
            : _serializer.Serialize(value);

    private T? DeserializePayload<T>(RedisValue value) =>
        _serializer is SystemTextJsonCacheSerializer stj
            ? stj.DeserializeFromUtf8Bytes<T>((byte[])value!)
            : _serializer.Deserialize<T>(value.ToString());

    private async Task<Result<TResult>> ExecuteWithRetryAsync<TResult>(
        string operation,
        Func<IDatabase, Task<Result<TResult>>> action,
        Action<Exception> logTerminalFailure,
        CancellationToken cancellationToken)
    {
        var maxRetries = Math.Max(0, _options.MaxRetries);
        var attempt = 0;

        while (true)
        {
            try
            {
                var db = GetDatabase();
                return await action(db).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt < maxRetries)
                {
                    attempt++;
                    Log.RetryAttempt(_logger, operation, attempt, maxRetries, ex);

                    var delay = ComputeRetryDelay(_options.RetryDelay, attempt, Random.Shared.NextDouble());
                    await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                logTerminalFailure(ex);
                CacheDiagnostics.RecordError(ProviderName, "CONNECTION_FAILED");
                return Result<TResult>.Failure(CacheErrors.ConnectionFailed(ex.Message));
            }
        }
    }

    private async Task<Result<T>> ExecuteFactoryAndCacheAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options,
        CancellationToken cancellationToken)
    {
        try
        {
            var value = await factory(cancellationToken).ConfigureAwait(false);
            if (!_disposed)
            {
                await SetAsync(key, value, options, cancellationToken).ConfigureAwait(false);
            }

            return Result<T>.Success(value);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.FactoryFailed(_logger, key, ex);
            CacheDiagnostics.RecordError(ProviderName, "FACTORY_FAILED");
            return Result<T>.Failure(CacheErrors.FactoryFailed(key, ex.Message));
        }
    }

    private IDatabase GetDatabase() => _connection.GetDatabase(_options.Database);

    private string BuildKey(string key) =>
        _instancePrefix is null ? key : $"{_instancePrefix}:{key}";

    private string BuildLockKey(string key) =>
        $"{BuildKey(key)}:__lock";

    private string BuildTagKey(string tag) =>
        _instancePrefix is null ? $"tag:{tag}" : $"{_instancePrefix}:tag:{tag}";

    private static string BuildKeyTagsKey(string fullKey) =>
        $"{fullKey}:__tags";

    private static string BuildSlidingKey(string fullKey) =>
        $"{fullKey}:__sliding";

    // DEF-05 & DEF-11: Reject keys using reserved internal prefixes (tag:) or suffixes (:__lock, :__tags, :__sliding)
    // to prevent distributed lock spoofing, tag index overwrite, and Redis WRONGTYPE crashes.
    private static void ValidateKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.StartsWith("tag:", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith(":__lock", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith(":__tags", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith(":__sliding", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Cache key '{key}' uses a reserved internal prefix or suffix.", nameof(key));
        }
    }

    private static TimeSpan? ResolveEffectiveAbsoluteDuration(CacheEntryOptions? options) =>
        (options as HybridCacheEntryOptions)?.DistributedCacheDuration ?? options?.AbsoluteExpirationRelativeToNow;

    private TimeSpan ResolveExpiry(CacheEntryOptions? options)
    {
        var effectiveAbs = ResolveEffectiveAbsoluteDuration(options);
        if (effectiveAbs is { } abs && options?.SlidingExpiration is { } sliding)
        {
            return abs <= sliding ? abs : sliding;
        }

        return effectiveAbs ?? options?.SlidingExpiration ?? _options.DefaultAbsoluteExpiration;
    }

    private static string EscapeRedisGlobPattern(string input) =>
        input
            .Replace(@"\", @"\\")
            .Replace("*", @"\*")
            .Replace("?", @"\?")
            .Replace("[", @"\[")
            .Replace("]", @"\]");
}
