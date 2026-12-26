// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace EricksonLopez.Caching.Redis;

/// <summary>
/// Provides a Native AOT-compatible <see cref="IBufferDistributedCache"/> and <see cref="IDistributedCache"/> implementation
/// backed by <see cref="IConnectionMultiplexer"/>, serving as the Redis L2 backend for
/// <see cref="Microsoft.Extensions.Caching.Hybrid.HybridCache"/> and <see cref="MicrosoftHybridCacheProvider"/>.
/// </summary>
public sealed class RedisDistributedCache : IBufferDistributedCache
{
    private const string DataField = "data";
    private const string AbsoluteExpirationField = "absexp";
    private const string SlidingExpirationField = "sldexp";
    private const long NotPresent = -1;

    private static readonly RedisValue[] HashFields =
    [
        AbsoluteExpirationField,
        SlidingExpirationField,
        DataField
    ];

    private static readonly RedisValue[] MetadataFields =
    [
        AbsoluteExpirationField,
        SlidingExpirationField
    ];

    private readonly IConnectionMultiplexer _connection;
    private readonly RedisCacheOptions _options;
    private readonly string? _instancePrefix;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisDistributedCache"/> class.
    /// </summary>
    /// <param name="connection">The Redis connection multiplexer. Cannot be <see langword="null"/>.</param>
    /// <param name="options">Redis cache configuration options. Cannot be <see langword="null"/>.</param>
    /// <param name="timeProvider">Optional time abstraction. Defaults to <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="connection"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public RedisDistributedCache(
        IConnectionMultiplexer connection,
        IOptions<RedisCacheOptions> options,
        TimeProvider? timeProvider = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _instancePrefix = NormalizeInstancePrefix(_options.InstanceName);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Retrieves a cached byte array by key and refreshes any configured sliding expiration window.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <returns>The cached byte array if present and not expired; otherwise, <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public byte[]? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return GetAndRefresh(key, getData: true);
    }

    /// <summary>
    /// Asynchronously retrieves a cached byte array by key and refreshes any configured sliding expiration window.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="token">A token checked for cancellation before the asynchronous Redis command starts.</param>
    /// <returns>
    /// A <see cref="Task{TResult}"/> representing the asynchronous operation. The result contains the cached byte array
    /// if present and not expired; otherwise, <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was already canceled before invocation.</exception>
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        token.ThrowIfCancellationRequested();
        return GetAndRefreshAsync(key, getData: true);
    }

    /// <summary>
    /// Attempts to retrieve a cached payload by key and write it directly into <paramref name="destination"/>.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="destination">The buffer writer receiving the cached bytes on a hit.</param>
    /// <returns><see langword="true"/> if the entry was found and written; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/> or <paramref name="destination"/> is <see langword="null"/>.
    /// </exception>
    public bool TryGet(string key, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(destination);
        var bytes = GetAndRefresh(key, getData: true);
        if (bytes is null)
        {
            return false;
        }

        destination.Write(bytes);
        return true;
    }

    /// <summary>
    /// Asynchronously attempts to retrieve a cached payload by key and write it directly into <paramref name="destination"/>.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="destination">The buffer writer receiving the cached bytes on a hit.</param>
    /// <param name="token">A token checked for cancellation before the asynchronous Redis command starts.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous operation. The result is <see langword="true"/>
    /// if the entry was found and written; otherwise, <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/> or <paramref name="destination"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was already canceled before invocation.</exception>
    public async ValueTask<bool> TryGetAsync(string key, IBufferWriter<byte> destination, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(destination);
        token.ThrowIfCancellationRequested();
        var bytes = await GetAndRefreshAsync(key, getData: true).ConfigureAwait(false);
        if (bytes is null)
        {
            return false;
        }

        destination.Write(bytes);
        return true;
    }

    /// <summary>
    /// Stores a byte array payload in Redis with the specified expiration options.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="value">The byte array payload to store.</param>
    /// <param name="options">The expiration options applied to the entry.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/>, <paramref name="value"/>, or <paramref name="options"/> is <see langword="null"/>.
    /// </exception>
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        SetCore(key, value, options);
    }

    /// <summary>
    /// Asynchronously stores a byte array payload in Redis with the specified expiration options.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="value">The byte array payload to store.</param>
    /// <param name="options">The expiration options applied to the entry.</param>
    /// <param name="token">A token checked for cancellation before the asynchronous Redis command starts.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous write operation.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/>, <paramref name="value"/>, or <paramref name="options"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was already canceled before invocation.</exception>
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        token.ThrowIfCancellationRequested();
        return SetCoreAsync(key, value, options);
    }

    /// <summary>
    /// Stores a multi-segment byte sequence in Redis with the specified expiration options.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="value">The byte sequence payload to store.</param>
    /// <param name="options">The expiration options applied to the entry.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/> or <paramref name="options"/> is <see langword="null"/>.
    /// </exception>
    public void Set(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(options);
        SetCore(key, value.ToArray(), options);
    }

    /// <summary>
    /// Asynchronously stores a multi-segment byte sequence in Redis with the specified expiration options.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="value">The byte sequence payload to store.</param>
    /// <param name="options">The expiration options applied to the entry.</param>
    /// <param name="token">A token checked for cancellation before the asynchronous Redis command starts.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous write operation.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="key"/> or <paramref name="options"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was already canceled before invocation.</exception>
    public ValueTask SetAsync(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(options);
        token.ThrowIfCancellationRequested();
        return new ValueTask(SetCoreAsync(key, value.ToArray(), options));
    }

    /// <summary>
    /// Refreshes the sliding expiration window of an existing entry without retrieving its payload.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public void Refresh(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _ = GetAndRefresh(key, getData: false);
    }

    /// <summary>
    /// Asynchronously refreshes the sliding expiration window of an existing entry without retrieving its payload.
    /// </summary>
    /// <param name="key">The cache key identifying the entry.</param>
    /// <param name="token">A token checked for cancellation before the asynchronous Redis command starts.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous refresh operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was already canceled before invocation.</exception>
    public Task RefreshAsync(string key, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        token.ThrowIfCancellationRequested();
        return GetAndRefreshAsync(key, getData: false);
    }

    /// <summary>
    /// Removes a cached entry from Redis by its key.
    /// </summary>
    /// <param name="key">The cache key identifying the entry to delete.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public void Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var db = GetDatabase();
        db.KeyDelete(BuildKey(key));
    }

    /// <summary>
    /// Asynchronously removes a cached entry from Redis by its key.
    /// </summary>
    /// <param name="key">The cache key identifying the entry to delete.</param>
    /// <param name="token">A token checked for cancellation before the asynchronous Redis command starts.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous delete operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was already canceled before invocation.</exception>
    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        token.ThrowIfCancellationRequested();
        var db = GetDatabase();
        return db.KeyDeleteAsync(BuildKey(key));
    }

    private byte[]? GetAndRefresh(string key, bool getData)
    {
        var db = GetDatabase();
        var redisKey = BuildKey(key);
        var fields = getData ? HashFields : MetadataFields;
        var results = db.HashGet(redisKey, fields);

        if (results.Length < 2)
        {
            return null;
        }

        var newExpiry = ComputeRefreshExpiry(results[0], results[1], _timeProvider.GetUtcNow());
        if (newExpiry <= TimeSpan.Zero)
        {
            db.KeyDelete(redisKey);
            return null;
        }

        if (newExpiry.HasValue)
        {
            db.KeyExpire(redisKey, newExpiry.Value);
        }

        return getData ? (byte[]?)results[2] : null;
    }

    private async Task<byte[]?> GetAndRefreshAsync(string key, bool getData)
    {
        var db = GetDatabase();
        var redisKey = BuildKey(key);
        var fields = getData ? HashFields : MetadataFields;
        var results = await db.HashGetAsync(redisKey, fields).ConfigureAwait(false);

        if (results.Length < 2)
        {
            return null;
        }

        var newExpiry = ComputeRefreshExpiry(results[0], results[1], _timeProvider.GetUtcNow());
        if (newExpiry <= TimeSpan.Zero)
        {
            await db.KeyDeleteAsync(redisKey).ConfigureAwait(false);
            return null;
        }

        if (newExpiry.HasValue)
        {
            await db.KeyExpireAsync(redisKey, newExpiry.Value).ConfigureAwait(false);
        }

        return getData ? (byte[]?)results[2] : null;
    }

    private void SetCore(string key, byte[] payload, DistributedCacheEntryOptions options)
    {
        var db = GetDatabase();
        var redisKey = BuildKey(key);
        var now = _timeProvider.GetUtcNow();
        var (absTicks, slidingTicks, ttl) = ResolveStorageMetadata(options, now);

        db.HashSet(
            redisKey,
            [
                new HashEntry(AbsoluteExpirationField, absTicks.ToString(CultureInfo.InvariantCulture)),
                new HashEntry(SlidingExpirationField, slidingTicks.ToString(CultureInfo.InvariantCulture)),
                new HashEntry(DataField, payload)
            ]);

        if (ttl.HasValue)
        {
            db.KeyExpire(redisKey, ttl.Value);
        }
    }

    private async Task SetCoreAsync(string key, byte[] payload, DistributedCacheEntryOptions options)
    {
        var db = GetDatabase();
        var redisKey = BuildKey(key);
        var now = _timeProvider.GetUtcNow();
        var (absTicks, slidingTicks, ttl) = ResolveStorageMetadata(options, now);

        await db.HashSetAsync(
            redisKey,
            [
                new HashEntry(AbsoluteExpirationField, absTicks.ToString(CultureInfo.InvariantCulture)),
                new HashEntry(SlidingExpirationField, slidingTicks.ToString(CultureInfo.InvariantCulture)),
                new HashEntry(DataField, payload)
            ]).ConfigureAwait(false);

        if (ttl.HasValue)
        {
            await db.KeyExpireAsync(redisKey, ttl.Value).ConfigureAwait(false);
        }
    }

    private (long AbsTicks, long SlidingTicks, TimeSpan? Ttl) ResolveStorageMetadata(
        DistributedCacheEntryOptions options,
        DateTimeOffset now)
    {
        DateTimeOffset? absoluteExpiration = null;
        if (options.AbsoluteExpirationRelativeToNow.HasValue)
        {
            absoluteExpiration = now.Add(options.AbsoluteExpirationRelativeToNow.Value);
        }
        else if (options.AbsoluteExpiration.HasValue)
        {
            absoluteExpiration = options.AbsoluteExpiration.Value;
        }
        else if (!options.SlidingExpiration.HasValue)
        {
            absoluteExpiration = now.Add(_options.DefaultAbsoluteExpiration);
        }

        var absTicks = absoluteExpiration?.UtcTicks ?? NotPresent;
        var slidingTicks = options.SlidingExpiration?.Ticks ?? NotPresent;

        TimeSpan? ttl = null;
        if (absoluteExpiration.HasValue && options.SlidingExpiration.HasValue)
        {
            var absRemaining = absoluteExpiration.Value - now;
            ttl = absRemaining < options.SlidingExpiration.Value ? absRemaining : options.SlidingExpiration.Value;
        }
        else if (absoluteExpiration.HasValue)
        {
            ttl = absoluteExpiration.Value - now;
        }
        else if (options.SlidingExpiration.HasValue)
        {
            ttl = options.SlidingExpiration.Value;
        }

        if (ttl.HasValue && ttl.Value <= TimeSpan.Zero)
        {
            ttl = TimeSpan.FromMilliseconds(1);
        }

        return (absTicks, slidingTicks, ttl);
    }

    private static TimeSpan? ComputeRefreshExpiry(
        RedisValue absValue,
        RedisValue slidingValue,
        DateTimeOffset now)
    {
        long absTicks = NotPresent;
        if (!absValue.IsNullOrEmpty && long.TryParse(absValue.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAbs))
        {
            absTicks = parsedAbs;
        }

        long slidingTicks = NotPresent;
        if (!slidingValue.IsNullOrEmpty && long.TryParse(slidingValue.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSliding))
        {
            slidingTicks = parsedSliding;
        }

        if (absTicks != NotPresent)
        {
            var absRemaining = new DateTimeOffset(absTicks, TimeSpan.Zero) - now;
            if (absRemaining <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            if (slidingTicks != NotPresent)
            {
                var slidingSpan = TimeSpan.FromTicks(slidingTicks);
                return absRemaining < slidingSpan ? absRemaining : slidingSpan;
            }

            return null;
        }

        if (slidingTicks > 0)
        {
            return TimeSpan.FromTicks(slidingTicks);
        }

        return null;
    }

    private IDatabase GetDatabase() => _connection.GetDatabase(_options.Database);

    private string BuildKey(string key) =>
        _instancePrefix is null ? key : $"{_instancePrefix}:{key}";

    private static string? NormalizeInstancePrefix(string? instanceName)
    {
        if (string.IsNullOrEmpty(instanceName))
        {
            return null;
        }

        var trimmed = instanceName.TrimEnd(':');
        return trimmed.Length == 0 ? null : trimmed;
    }
}
