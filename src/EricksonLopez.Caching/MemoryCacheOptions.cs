// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Caching;

/// <summary>
/// Represents configuration options for the in-memory cache provider.
/// </summary>
public sealed class MemoryCacheOptions
{
    private int? _maxCapacity;
    private TimeSpan? _expirationScanFrequency;
    private TimeSpan? _defaultAbsoluteExpiration;
    private double _compactPercentage = 0.25;

    /// <summary>
    /// Gets or sets the maximum number of entries allowed in the cache.
    /// When the limit is exceeded, compaction evicts the least recently accessed entries
    /// according to <see cref="CompactPercentage"/>.
    /// </summary>
    /// <value>
    /// A strictly positive integer representing the entry count limit, or <see langword="null"/> for unbounded capacity.
    /// The default value is <see langword="null"/>.
    /// </value>
    /// <remarks>
    /// <para>
    /// When <see langword="null"/> (the default), capacity is unbounded.
    /// </para>
    /// <para>
    /// Production guidance: configure a finite <c>MaxCapacity</c> (for example, <c>50_000</c>) in production
    /// environments to prevent out-of-memory conditions under high key cardinality or adversarial workloads.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Assigned value is less than or equal to zero.</exception>
    public int? MaxCapacity
    {
        get => _maxCapacity;
        set
        {
            if (value.HasValue && value.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "MaxCapacity must be strictly positive.");
            }
            _maxCapacity = value;
        }
    }

    /// <summary>
    /// Gets or sets the interval at which a background timer actively scans and evicts expired cache entries
    /// and prunes empty tag indexes.
    /// </summary>
    /// <value>
    /// A strictly positive <see cref="TimeSpan"/> interval, or <see langword="null"/> to disable active background sweeps
    /// (eviction then occurs lazily or via explicit calls to <see cref="MemoryCacheProvider.RemoveExpiredEntries"/>).
    /// The default value is <see langword="null"/>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">Assigned value is less than or equal to <see cref="TimeSpan.Zero"/>.</exception>
    public TimeSpan? ExpirationScanFrequency
    {
        get => _expirationScanFrequency;
        set
        {
            if (value.HasValue && value.Value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "ExpirationScanFrequency must be strictly positive.");
            }
            _expirationScanFrequency = value;
        }
    }

    /// <summary>
    /// Gets or sets an optional default absolute expiration applied to entries stored without explicit
    /// <see cref="CacheEntryOptions.AbsoluteExpirationRelativeToNow"/> or <see cref="CacheEntryOptions.SlidingExpiration"/>.
    /// </summary>
    /// <value>
    /// A strictly positive <see cref="TimeSpan"/> not exceeding <see cref="CacheEntryOptions.MaxAllowedDuration"/>,
    /// or <see langword="null"/> for no default expiration. The default value is <see langword="null"/>.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Assigned value is less than or equal to <see cref="TimeSpan.Zero"/> or exceeds <see cref="CacheEntryOptions.MaxAllowedDuration"/>.
    /// </exception>
    public TimeSpan? DefaultAbsoluteExpiration
    {
        get => _defaultAbsoluteExpiration;
        set
        {
            if (value.HasValue && (value.Value <= TimeSpan.Zero || value.Value > CacheEntryOptions.MaxAllowedDuration))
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
    /// Gets or sets the fraction of entries to evict when <see cref="MaxCapacity"/> is reached.
    /// </summary>
    /// <value>
    /// A finite fraction in the inclusive range <c>[0.05, 0.50]</c> (5% to 50%). The default value is <c>0.25</c> (25%).
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException">Assigned value is <see cref="double.NaN"/>, less than <c>0.05</c>, or greater than <c>0.50</c>.</exception>
    public double CompactPercentage
    {
        get => _compactPercentage;
        set
        {
            if (double.IsNaN(value) || value is < 0.05 or > 0.50)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "CompactPercentage must be between 0.05 and 0.50.");
            }
            _compactPercentage = value;
        }
    }
}
