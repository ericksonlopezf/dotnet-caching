// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Caching.Redis;

/// <summary>
/// Represents configuration options for the Redis L2 cache provider and <see cref="RedisDistributedCache"/>.
/// </summary>
public sealed class RedisCacheOptions
{
    private string _configuration = "localhost:6379,abortConnect=false";
    private TimeSpan _defaultAbsoluteExpiration = TimeSpan.FromMinutes(5);
    private int _database;
    private int _maxRetries = 3;
    private TimeSpan _retryDelay = TimeSpan.FromMilliseconds(100);
    private TimeSpan _lockTimeout = TimeSpan.FromSeconds(30);
    private TimeSpan _lockRetryInterval = TimeSpan.FromMilliseconds(50);
    private TimeSpan _maxLockWaitTime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the StackExchange.Redis connection configuration string.
    /// </summary>
    /// <value>
    /// A non-empty connection string. The default value is <c>"localhost:6379,abortConnect=false"</c>.
    /// </value>
    /// <exception cref="ArgumentException">
    /// Assigned value is <see langword="null"/>, empty, or consists exclusively of white-space characters.
    /// </exception>
    public string Configuration
    {
        get => _configuration;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            _configuration = value;
        }
    }

    /// <summary>
    /// Gets or sets the optional instance name prefix prepended to all cache keys for namespace isolation.
    /// </summary>
    /// <value>
    /// A key prefix string (trailing colons are trimmed internally), or <see langword="null"/> for no prefix.
    /// The default value is <see langword="null"/>.
    /// </value>
    public string? InstanceName { get; set; }

    /// <summary>
    /// Gets or sets the default absolute expiration relative to now for cache entries when not explicitly specified.
    /// </summary>
    /// <value>
    /// A strictly positive <see cref="TimeSpan"/> not exceeding <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// The default value is <c>5 minutes</c>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Assigned value is less than or equal to <see cref="TimeSpan.Zero"/> or exceeds <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// </exception>
    public TimeSpan DefaultAbsoluteExpiration
    {
        get => _defaultAbsoluteExpiration;
        set
        {
            if (value <= TimeSpan.Zero || value > CacheEntryOptions.MaxAllowedDuration)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"DefaultAbsoluteExpiration must be strictly positive and cannot exceed {CacheEntryOptions.MaxAllowedDuration.TotalDays} days.");
            }

            _defaultAbsoluteExpiration = value;
        }
    }

    /// <summary>
    /// Gets or sets the Redis logical database index to use.
    /// </summary>
    /// <value>
    /// <c>-1</c> for the server default database, or a non-negative integer index. The default value is <c>0</c>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">Assigned value is less than <c>-1</c>.</exception>
    public int Database
    {
        get => _database;
        set
        {
            if (value < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Database index cannot be less than -1.");
            }

            _database = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum number of retry attempts for transient Redis failures before returning a failure result.
    /// </summary>
    /// <value>
    /// A non-negative retry count. The default value is <c>3</c> attempts.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">Assigned value is negative.</exception>
    public int MaxRetries
    {
        get => _maxRetries;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "MaxRetries cannot be negative.");
            }

            _maxRetries = value;
        }
    }

    /// <summary>
    /// Gets or sets the base delay between retry attempts for transient network or Redis failures.
    /// </summary>
    /// <value>
    /// A non-negative <see cref="TimeSpan"/> not exceeding <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// The default value is <c>100 milliseconds</c>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Assigned value is negative or exceeds <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// </exception>
    public TimeSpan RetryDelay
    {
        get => _retryDelay;
        set
        {
            if (value < TimeSpan.Zero || value > CacheEntryOptions.MaxAllowedDuration)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"RetryDelay cannot be negative or exceed {CacheEntryOptions.MaxAllowedDuration.TotalDays} days.");
            }

            _retryDelay = value;
        }
    }

    /// <summary>
    /// Gets or sets the time-to-live for the distributed stampede-protection lock in Redis,
    /// preventing deadlocks if a lock holder terminates unexpectedly.
    /// </summary>
    /// <value>
    /// A strictly positive <see cref="TimeSpan"/> not exceeding <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// The default value is <c>30 seconds</c>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Assigned value is less than or equal to <see cref="TimeSpan.Zero"/> or exceeds <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// </exception>
    public TimeSpan LockTimeout
    {
        get => _lockTimeout;
        set
        {
            if (value <= TimeSpan.Zero || value > CacheEntryOptions.MaxAllowedDuration)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"LockTimeout must be strictly positive and cannot exceed {CacheEntryOptions.MaxAllowedDuration.TotalDays} days.");
            }

            _lockTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets the base polling interval while waiting for another instance holding the distributed lock.
    /// </summary>
    /// <value>
    /// A strictly positive <see cref="TimeSpan"/> not exceeding <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// The default value is <c>50 milliseconds</c>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Assigned value is less than or equal to <see cref="TimeSpan.Zero"/> or exceeds <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// </exception>
    public TimeSpan LockRetryInterval
    {
        get => _lockRetryInterval;
        set
        {
            if (value <= TimeSpan.Zero || value > CacheEntryOptions.MaxAllowedDuration)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"LockRetryInterval must be strictly positive and cannot exceed {CacheEntryOptions.MaxAllowedDuration.TotalDays} days.");
            }

            _lockRetryInterval = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum total time to wait for a distributed lock before executing the factory as a fallback.
    /// </summary>
    /// <value>
    /// A non-negative <see cref="TimeSpan"/> not exceeding <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// The default value is <c>30 seconds</c>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Assigned value is negative or exceeds <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// </exception>
    public TimeSpan MaxLockWaitTime
    {
        get => _maxLockWaitTime;
        set
        {
            if (value < TimeSpan.Zero || value > CacheEntryOptions.MaxAllowedDuration)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"MaxLockWaitTime cannot be negative or exceed {CacheEntryOptions.MaxAllowedDuration.TotalDays} days.");
            }

            _maxLockWaitTime = value;
        }
    }

    /// <summary>
    /// Gets or sets an optional custom serializer for cached items.
    /// </summary>
    /// <value>
    /// An <see cref="ICacheSerializer"/> instance, or <see langword="null"/> to fall back to <see cref="JsonSerializerContext"/>
    /// or <see cref="SystemTextJsonCacheSerializer.Default"/>. The default value is <see langword="null"/>.
    /// </value>
    public ICacheSerializer? Serializer { get; set; }

    /// <summary>
    /// Gets or sets an optional source-generated <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>
    /// used to construct a reflection-free <see cref="SystemTextJsonCacheSerializer"/> for Native AOT deployments
    /// when <see cref="Serializer"/> is not set.
    /// </summary>
    /// <value>
    /// A <see cref="System.Text.Json.Serialization.JsonSerializerContext"/> instance, or <see langword="null"/>.
    /// The default value is <see langword="null"/>.
    /// </value>
    public System.Text.Json.Serialization.JsonSerializerContext? JsonSerializerContext { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether cache read operations (such as <c>GetAsync</c> and <c>ExistsAsync</c>)
    /// should fail open (return cache miss <c>Result.Success(default)</c>) when Redis is unavailable,
    /// rather than returning an error result. Defaults to <see langword="false"/>.
    /// </summary>
    public bool FailOpen { get; set; }
}
