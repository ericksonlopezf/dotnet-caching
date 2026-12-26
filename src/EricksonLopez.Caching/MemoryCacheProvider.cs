// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Result;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Caching;

/// <summary>
/// Provides a thread-safe in-memory cache provider with stampede protection, tag-based eviction,
/// fail-safe stale tolerance, LRU compaction, optional background cleanup, and prefix invalidation.
/// </summary>
/// <remarks>
/// Operations throw <see cref="ObjectDisposedException"/> after <see cref="Dispose"/> has been called.
/// </remarks>
public sealed class MemoryCacheProvider : ITaggedCacheProvider, IDisposable
{
    private const string ProviderName = "memory";
    private const int StripeMask = 63;

    private readonly ConcurrentDictionary<string, MemoryCacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LockHolder> _locks = new(StringComparer.Ordinal);
    private readonly Lock _locksSync = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _tagKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<string>> _keyTags = new(StringComparer.Ordinal);
    private readonly Lock[] _keyStripes = CreateStripes();
    private readonly TimeProvider _timeProvider;
    private readonly MemoryCacheOptions _options;
    private readonly ITimer? _cleanupTimer;
    private int _isCompacting;
    private int _disposed;

    private sealed class LockHolder : IDisposable
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount = 1;
        public int ActiveWaiters = 1;
        public CancellationTokenSource? FlightCts;

        public void OnCallerCanceled()
        {
            if (Interlocked.Decrement(ref ActiveWaiters) == 0)
            {
                Volatile.Read(ref FlightCts)?.Cancel();
            }
        }

        public void Dispose() => Semaphore.Dispose();
    }

    private static Lock[] CreateStripes()
    {
        var stripes = new Lock[StripeMask + 1];
        for (var i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new Lock();
        }

        return stripes;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MemoryCacheProvider"/> class with optional time provider.
    /// </summary>
    /// <param name="timeProvider">Optional time provider for unit testing expiration.</param>
    public MemoryCacheProvider(TimeProvider? timeProvider = null)
        : this((MemoryCacheOptions?)null, timeProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MemoryCacheProvider"/> class with Microsoft DI options.
    /// </summary>
    /// <param name="options">Configuration options wrapped in <see cref="IOptions{MemoryCacheOptions}"/>.</param>
    /// <param name="timeProvider">Optional time provider for unit testing expiration.</param>
    public MemoryCacheProvider(IOptions<MemoryCacheOptions>? options, TimeProvider? timeProvider = null)
        : this(options?.Value, timeProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MemoryCacheProvider"/> class with explicit configuration options.
    /// </summary>
    /// <param name="options">Configuration options.</param>
    /// <param name="timeProvider">Optional time provider for unit testing expiration.</param>
    public MemoryCacheProvider(MemoryCacheOptions? options, TimeProvider? timeProvider = null)
    {
        _options = options ?? new MemoryCacheOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (_options.ExpirationScanFrequency.HasValue)
        {
            using var suppressedFlow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
            _cleanupTimer = _timeProvider.CreateTimer(
                static state =>
                {
                    var provider = (MemoryCacheProvider)state!;
                    if (Volatile.Read(ref provider._disposed) == 0)
                    {
                        provider.RemoveExpiredEntries();
                    }
                },
                this,
                _options.ExpirationScanFrequency.Value,
                _options.ExpirationScanFrequency.Value);
        }
    }

    /// <inheritdoc />
    public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get", ProviderName, key);

        var now = _timeProvider.GetUtcNow();

        if (!_entries.TryGetValue(key, out var entry))
        {
            CacheDiagnostics.RecordMiss(ProviderName, nameof(GetAsync));
            return Task.FromResult(Result<T?>.Success(default));
        }

        if (entry.IsExpired(now))
        {
            if (!entry.IsWithinStaleWindow(now) && TryRemoveExpiredEntryIfSame(key, entry))
            {
                CacheDiagnostics.RecordEviction(ProviderName, "expired");
            }

            CacheDiagnostics.RecordMiss(ProviderName, nameof(GetAsync));
            return Task.FromResult(Result<T?>.Success(default));
        }

        if (TryExtractValue<T>(entry, now, out var typedValue))
        {
            CacheDiagnostics.RecordHit(ProviderName, nameof(GetAsync));
            return Task.FromResult(Result<T?>.Success(typedValue));
        }

        CacheDiagnostics.RecordMiss(ProviderName, nameof(GetAsync));
        return Task.FromResult(Result<T?>.Success(default));
    }

    /// <inheritdoc />
    public async Task<Result<T>> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get_or_create", ProviderName, key);

        var now = _timeProvider.GetUtcNow();
        if (_entries.TryGetValue(key, out var initialEntry) &&
            !initialEntry.IsExpired(now) &&
            TryExtractValue<T>(initialEntry, now, out var initialValue))
        {
            CacheDiagnostics.RecordHit(ProviderName, nameof(GetOrCreateAsync));
            return Result<T>.Success(initialValue!);
        }

        LockHolder lockHolder;
        lock (_locksSync)
        {
            if (_locks.TryGetValue(key, out var existing))
            {
                existing.RefCount++;
                Interlocked.Increment(ref existing.ActiveWaiters);
                lockHolder = existing;
            }
            else
            {
                lockHolder = new LockHolder();
                _locks[key] = lockHolder;
            }
        }

        var canceledByToken = 0;
        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(
                state =>
                {
                    if (Interlocked.Exchange(ref canceledByToken, 1) == 0)
                    {
                        ((LockHolder)state!).OnCallerCanceled();
                    }
                },
                lockHolder)
            : default;

        var lockAcquired = false;
        var releaseDeferredToContinuation = false;
        try
        {
            await lockHolder.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockAcquired = true;

            now = _timeProvider.GetUtcNow();
            if (_entries.TryGetValue(key, out var doubleCheckEntry) &&
                !doubleCheckEntry.IsExpired(now) &&
                TryExtractValue<T>(doubleCheckEntry, now, out var doubleCheckValue))
            {
                CacheDiagnostics.RecordStampedePrevented(ProviderName);
                return Result<T>.Success(doubleCheckValue!);
            }

            using var flightCts = new CancellationTokenSource();
            Volatile.Write(ref lockHolder.FlightCts, flightCts);

            Task<T> factoryTask;
            try
            {
                factoryTask = factory(flightCts.Token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return HandleFactoryException<T>(key, ex);
            }

            try
            {
                var value = await factoryTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                await SetAsync(key, value, options, CancellationToken.None).ConfigureAwait(false);
                return Result<T>.Success(value);
            }
            catch (OperationCanceledException) when (!flightCts.IsCancellationRequested && !factoryTask.IsCompleted)
            {
                // Impatient leader cancelled while other single-flight waiters remain active:
                // hand off completion + cache population before releasing the semaphore.
                releaseDeferredToContinuation = true;
                _ = CompleteDeferredFlightAsync(key, factoryTask, options, lockHolder);
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return HandleFactoryException<T>(key, ex);
            }
        }
        finally
        {
            if (Interlocked.Exchange(ref canceledByToken, 1) == 0)
            {
                Interlocked.Decrement(ref lockHolder.ActiveWaiters);
            }

            if (lockAcquired && !releaseDeferredToContinuation)
            {
                ReleaseAndUnrefLock(key, lockHolder);
            }
            else if (!lockAcquired)
            {
                UnrefLockOnly(key, lockHolder);
            }
        }
    }

    private async Task CompleteDeferredFlightAsync<T>(
        string key,
        Task<T> factoryTask,
        CacheEntryOptions? options,
        LockHolder lockHolder)
    {
        try
        {
            var value = await factoryTask.ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 0)
            {
                await SetAsync(key, value, options, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Surviving followers will re-evaluate under lock and execute their own fallback/retry.
        }
        finally
        {
            ReleaseAndUnrefLock(key, lockHolder);
        }
    }

    private Result<T> HandleFactoryException<T>(string key, Exception ex)
    {
        if (_entries.TryGetValue(key, out var staleEntry) &&
            staleEntry.IsWithinStaleWindow(_timeProvider.GetUtcNow()) &&
            TryExtractStaleValue<T>(staleEntry, out var staleValue))
        {
            CacheDiagnostics.RecordHit(ProviderName, "fail-safe");
            return Result<T>.Success(staleValue!);
        }

        CacheDiagnostics.RecordError(ProviderName, "FACTORY_FAILED");
        return Result<T>.Failure(new Error("Cache.Memory.FactoryFailed", $"Factory execution failed for cache key '{key}': {ex.Message}"));
    }

    /// <inheritdoc />
    public Task<Result<bool>> SetAsync<T>(
        string key,
        T value,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set", ProviderName, key);

        if (_options.MaxCapacity.HasValue && !_entries.ContainsKey(key) && _entries.Count >= _options.MaxCapacity.Value)
        {
            CompactIfNeeded();
        }

        var now = _timeProvider.GetUtcNow();
        DateTimeOffset? absolute = options?.AbsoluteExpirationRelativeToNow.HasValue == true
            ? now.Add(options.AbsoluteExpirationRelativeToNow.Value)
            : options?.SlidingExpiration is null && _options.DefaultAbsoluteExpiration.HasValue
                ? now.Add(_options.DefaultAbsoluteExpiration.Value)
                : null;

        var entry = new MemoryCacheEntry(
            value: value,
            createdAt: now,
            absoluteExpiration: absolute,
            slidingExpiration: options?.SlidingExpiration,
            failSafeMaxStale: options?.FailSafeMaxStale);

        List<string>? validTags = null;
        if (options?.Tags is not null)
        {
            foreach (var tag in options.Tags)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    validTags ??= [];
                    validTags.Add(tag);
                }
            }
        }

        lock (GetKeyStripe(key))
        {
            _entries[key] = entry;
            RemoveKeyFromTagsCore(key);

            if (validTags is not null)
            {
                foreach (var tag in validTags)
                {
                    AddKeyToTagSet(tag, key);
                }

                _keyTags[key] = validTags;
            }
        }

        return Task.FromResult(Result<bool>.Success(true));
    }

    /// <inheritdoc />
    public Task<Result<bool>> SetWithTagsAsync<T>(
        string key,
        T value,
        IEnumerable<string> tags,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(tags);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set_with_tags", ProviderName, key);

        var tagList = (options?.Tags ?? [])
            .Concat(tags)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        CacheEntryOptions mergedOptions = options is HybridCacheEntryOptions hybrid
            ? new HybridCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = hybrid.LocalCacheDuration ?? hybrid.AbsoluteExpirationRelativeToNow,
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

        return SetAsync(key, value, mergedOptions, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove", ProviderName, key);

        var removed = TryRemoveEntryAndTags(key);
        if (removed)
        {
            CacheDiagnostics.RecordEviction(ProviderName, "explicit");
        }

        return Task.FromResult(Result<bool>.Success(removed));
    }

    /// <inheritdoc />
    public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_prefix", ProviderName, prefix);

        long evictedCount = 0;
        foreach (var kvp in _entries)
        {
            if (kvp.Key.StartsWith(prefix, StringComparison.Ordinal) && TryRemoveEntryAndTags(kvp.Key))
            {
                evictedCount++;
            }
        }

        CacheDiagnostics.RecordEviction(ProviderName, "prefix", evictedCount);
        return Task.FromResult(Result<bool>.Success(true));
    }

    /// <inheritdoc />
    public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("exists", ProviderName, key);

        var now = _timeProvider.GetUtcNow();
        var exists = _entries.TryGetValue(key, out var entry) && !entry.IsExpired(now);
        return Task.FromResult(Result<bool>.Success(exists));
    }

    /// <inheritdoc />
    public Task<Result<IReadOnlyDictionary<string, T>>> GetManyAsync<T>(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("get_many", ProviderName, "multiple");

        var now = _timeProvider.GetUtcNow();
        var result = new Dictionary<string, T>(StringComparer.Ordinal);

        foreach (var key in keys)
        {
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            if (_entries.TryGetValue(key, out var entry))
            {
                if (entry.IsExpired(now))
                {
                    if (!entry.IsWithinStaleWindow(now) && TryRemoveExpiredEntryIfSame(key, entry))
                    {
                        CacheDiagnostics.RecordEviction(ProviderName, "expired");
                    }
                    CacheDiagnostics.RecordMiss(ProviderName, nameof(GetManyAsync));
                    continue;
                }

                if (TryExtractValue<T>(entry, now, out var typedValue))
                {
                    result[key] = typedValue!;
                    CacheDiagnostics.RecordHit(ProviderName, nameof(GetManyAsync));
                }
                else
                {
                    CacheDiagnostics.RecordMiss(ProviderName, nameof(GetManyAsync));
                }
            }
            else
            {
                CacheDiagnostics.RecordMiss(ProviderName, nameof(GetManyAsync));
            }
        }

        return Task.FromResult(Result<IReadOnlyDictionary<string, T>>.Success(result));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> SetManyAsync<T>(
        IEnumerable<KeyValuePair<string, T>> items,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("set_many", ProviderName, "multiple");

        foreach (var kvp in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await SetAsync(kvp.Key, kvp.Value, options, cancellationToken).ConfigureAwait(false);
        }

        return Result<bool>.Success(true);
    }

    /// <inheritdoc />
    public Task<Result<long>> RemoveManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_many", ProviderName, "multiple");

        long count = 0;
        foreach (var key in keys)
        {
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            if (TryRemoveEntryAndTags(key))
            {
                count++;
            }
        }

        CacheDiagnostics.RecordEviction(ProviderName, "explicit_bulk", count);
        return Task.FromResult(Result<long>.Success(count));
    }

    /// <inheritdoc />
    public Task<Result<bool>> ExpireAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        if (timeToLive <= TimeSpan.Zero || timeToLive > CacheEntryOptions.MaxAllowedDuration)
        {
            return Task.FromResult(Result<bool>.Failure(new Error(
                "Cache.InvalidTimeToLive",
                $"TimeToLive must be strictly positive and cannot exceed {CacheEntryOptions.MaxAllowedDuration.TotalDays} days.")));
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("expire", ProviderName, key);

        var now = _timeProvider.GetUtcNow();
        if (_entries.TryGetValue(key, out var entry) && !entry.IsExpired(now))
        {
            entry.AbsoluteExpiration = now.Add(timeToLive);
            return Task.FromResult(Result<bool>.Success(true));
        }

        return Task.FromResult(Result<bool>.Success(false));
    }

    /// <inheritdoc />
    public Task<Result<bool>> RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("refresh", ProviderName, key);

        var now = _timeProvider.GetUtcNow();
        if (_entries.TryGetValue(key, out var entry) && !entry.IsExpired(now))
        {
            entry.LastAccessedAt = now;
            return Task.FromResult(Result<bool>.Success(true));
        }

        return Task.FromResult(Result<bool>.Success(false));
    }

    /// <summary>
    /// Releases the background expiration timer and clears all cached entries and tag indices.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent; subsequent calls complete immediately.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cleanupTimer?.Dispose();
        _entries.Clear();
        _tagKeys.Clear();
        _keyTags.Clear();
    }

    /// <inheritdoc />
    public Task<Result<bool>> RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = CacheDiagnostics.StartActivity("remove_by_tag", ProviderName, tag);

        if (!_tagKeys.TryGetValue(tag, out var keySet))
        {
            return Task.FromResult(Result<bool>.Success(false));
        }

        List<string> keys;
        lock (keySet)
        {
            keys = [.. keySet.Keys];
            _tagKeys.TryRemove(KeyValuePair.Create(tag, keySet));
        }

        long removedCount = 0;
        foreach (var key in keys)
        {
            if (TryRemoveEntryAndTags(key))
            {
                removedCount++;
            }
        }

        CacheDiagnostics.RecordEviction(ProviderName, "tag", removedCount);
        return Task.FromResult(Result<bool>.Success(keys.Count > 0));
    }

    /// <inheritdoc />
    public async Task<Result<bool>> RemoveByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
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
    /// Scans the internal cache storage and actively evicts all entries whose expiration duration has elapsed
    /// and are no longer eligible for stale fallback, pruning empty tag indices.
    /// </summary>
    /// <returns>The number of expired entries evicted from memory.</returns>
    /// <exception cref="ObjectDisposedException">The cache provider has been disposed.</exception>
    public int RemoveExpiredEntries()
    {
        ThrowIfDisposed();
        var now = _timeProvider.GetUtcNow();
        var evictedCount = 0;

        foreach (var kvp in _entries)
        {
            var entry = kvp.Value;
            if (entry.IsExpired(now) && !entry.IsWithinStaleWindow(now) && TryRemoveExpiredEntryIfSame(kvp.Key, entry))
            {
                evictedCount++;
            }
        }

        CacheDiagnostics.RecordEviction(ProviderName, "expired_sweep", evictedCount);

        foreach (var (tag, tagSet) in _tagKeys)
        {
            if (tagSet.IsEmpty)
            {
                lock (tagSet)
                {
                    if (tagSet.IsEmpty)
                    {
                        _tagKeys.TryRemove(KeyValuePair.Create(tag, tagSet));
                    }
                }
            }
        }

        return evictedCount;
    }

    private void CompactIfNeeded()
    {
        if (Interlocked.CompareExchange(ref _isCompacting, 1, 0) != 0)
        {
            return;
        }

        try
        {
            RemoveExpiredEntries();
            var maxCapacity = _options.MaxCapacity!.Value;
            if (_entries.Count < maxCapacity)
            {
                return;
            }

            var candidates = new List<(string Key, long Ticks)>();
            foreach (var kvp in _entries)
            {
                candidates.Add((kvp.Key, kvp.Value.LastAccessedAtTicks));
            }

            candidates.Sort(static (a, b) => a.Ticks.CompareTo(b.Ticks));
            var countToEvict = Math.Min(candidates.Count, Math.Max(1, (int)(maxCapacity * _options.CompactPercentage)));
            long evicted = 0;
            for (var i = 0; i < countToEvict; i++)
            {
                if (TryRemoveEntryAndTags(candidates[i].Key))
                {
                    evicted++;
                }
            }

            CacheDiagnostics.RecordEviction(ProviderName, "capacity_compaction", evicted);
        }
        finally
        {
            Volatile.Write(ref _isCompacting, 0);
        }
    }

    private static bool TryExtractValue<T>(MemoryCacheEntry entry, DateTimeOffset now, out T? result)
    {
        if (entry.Value is T typed)
        {
            entry.LastAccessedAt = now;
            result = typed;
            return true;
        }

        if (entry.Value is null && default(T) is null)
        {
            entry.LastAccessedAt = now;
            result = default;
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryExtractStaleValue<T>(MemoryCacheEntry entry, out T? result)
    {
        if (entry.Value is T typed)
        {
            result = typed;
            return true;
        }

        if (entry.Value is null && default(T) is null)
        {
            result = default;
            return true;
        }

        result = default;
        return false;
    }

    private Lock GetKeyStripe(string key) =>
        _keyStripes[StringComparer.Ordinal.GetHashCode(key) & StripeMask];

    private void AddKeyToTagSet(string tag, string key)
    {
        while (true)
        {
            var tagSet = _tagKeys.GetOrAdd(tag, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
            lock (tagSet)
            {
                if (_tagKeys.TryGetValue(tag, out var active) && ReferenceEquals(active, tagSet))
                {
                    tagSet[key] = 0;
                    return;
                }
            }
        }
    }

    private bool TryRemoveEntryAndTags(string key)
    {
        lock (GetKeyStripe(key))
        {
            var removed = _entries.TryRemove(key, out _);
            RemoveKeyFromTagsCore(key);
            return removed;
        }
    }

    private bool TryRemoveExpiredEntryIfSame(string key, MemoryCacheEntry expectedEntry)
    {
        lock (GetKeyStripe(key))
        {
            if (_entries.TryRemove(KeyValuePair.Create(key, expectedEntry)))
            {
                RemoveKeyFromTagsCore(key);
                return true;
            }

            return false;
        }
    }

    private void RemoveKeyFromTagsCore(string key)
    {
        if (_keyTags.TryRemove(key, out var tags))
        {
            foreach (var tag in tags)
            {
                if (_tagKeys.TryGetValue(tag, out var tagSet))
                {
                    lock (tagSet)
                    {
                        tagSet.TryRemove(key, out _);
                        if (tagSet.IsEmpty)
                        {
                            _tagKeys.TryRemove(KeyValuePair.Create(tag, tagSet));
                        }
                    }
                }
            }
        }
    }

    private void ReleaseAndUnrefLock(string key, LockHolder lockHolder)
    {
        lockHolder.Semaphore.Release();
        UnrefLockOnly(key, lockHolder);
    }

    private void UnrefLockOnly(string key, LockHolder lockHolder)
    {
        lock (_locksSync)
        {
            lockHolder.RefCount--;
            if (lockHolder.RefCount == 0)
            {
                _locks.TryRemove(KeyValuePair.Create(key, lockHolder));
                lockHolder.Dispose();
            }
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
