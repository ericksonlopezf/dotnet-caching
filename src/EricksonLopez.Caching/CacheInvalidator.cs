// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Result;
using Microsoft.Extensions.Logging;

namespace EricksonLopez.Caching;

/// <summary>
/// Provides the canonical implementation of <see cref="ICacheInvalidator"/> backed by <see cref="ICacheProvider"/>.
/// </summary>
public sealed partial class CacheInvalidator : ICacheInvalidator
{
    private readonly ICacheProvider _cacheProvider;
    private readonly ILogger<CacheInvalidator>? _logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Cache entries invalidated for prefix: {Prefix}")]
    private static partial void LogCacheInvalidated(ILogger logger, string prefix);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Cache entries invalidated for tag: {Tag}")]
    private static partial void LogCacheTagInvalidated(ILogger logger, string tag);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Cache entry invalidated for key: {Key}")]
    private static partial void LogCacheKeyInvalidated(ILogger logger, string key);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Cache entries invalidated. Count: {Count}")]
    private static partial void LogCacheKeysInvalidated(ILogger logger, long count);

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheInvalidator"/> class.
    /// </summary>
    /// <param name="cacheProvider">The underlying cache provider used to execute invalidations.</param>
    /// <param name="logger">Optional logger instance for diagnostic invalidation events.</param>
    /// <exception cref="ArgumentNullException"><paramref name="cacheProvider"/> is <see langword="null"/>.</exception>
    public CacheInvalidator(
        ICacheProvider cacheProvider,
        ILogger<CacheInvalidator>? logger = null)
    {
        _cacheProvider = cacheProvider ?? throw new ArgumentNullException(nameof(cacheProvider));
        _logger = logger;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns a failed <see cref="Result{TValue}"/> with error code <c>Cache.InvalidKey</c> when
    /// <paramref name="key"/> is <see langword="null"/>, empty, or whitespace.
    /// </remarks>
    public async Task<Result<bool>> InvalidateAsync(string key, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return Result<bool>.Failure(new Error("Cache.InvalidKey", "The cache invalidation key cannot be null or empty."));
        }

        var result = await _cacheProvider.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && result.Value && _logger is not null)
        {
            LogCacheKeyInvalidated(_logger, key);
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task<Result<long>> InvalidateManyAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var result = await _cacheProvider.RemoveManyAsync(keys, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && _logger is not null)
        {
            LogCacheKeysInvalidated(_logger, result.Value);
        }

        return result;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns a failed <see cref="Result{TValue}"/> with error code <c>Cache.InvalidPrefix</c> when
    /// <paramref name="prefix"/> is <see langword="null"/>, empty, or whitespace.
    /// </remarks>
    public async Task<Result<bool>> InvalidateByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return Result<bool>.Failure(new Error("Cache.InvalidPrefix", "The cache invalidation prefix cannot be null or empty."));
        }

        var result = await _cacheProvider.RemoveByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && _logger is not null)
        {
            LogCacheInvalidated(_logger, prefix);
        }

        return result;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Skips null or whitespace entries in <paramref name="prefixes"/> and returns <see cref="Result{TValue}"/>
    /// containing <see langword="false"/> if any individual prefix invalidation fails.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="prefixes"/> is <see langword="null"/>.</exception>
    public async Task<Result<bool>> InvalidateByPrefixesAsync(IEnumerable<string> prefixes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefixes);

        var allSucceeded = true;
        foreach (var prefix in prefixes)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                continue;
            }

            var result = await InvalidateByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                allSucceeded = false;
            }
        }

        return Result<bool>.Success(allSucceeded);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns a failed <see cref="Result{TValue}"/> with error code <c>Cache.InvalidTag</c> when
    /// <paramref name="tag"/> is <see langword="null"/>, empty, or whitespace, or <c>Cache.TagsNotSupported</c>
    /// when the underlying <see cref="ICacheProvider"/> does not implement <see cref="ITaggedCacheProvider"/>.
    /// </remarks>
    public async Task<Result<bool>> InvalidateByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return Result<bool>.Failure(new Error("Cache.InvalidTag", "The cache invalidation tag cannot be null or empty."));
        }

        if (_cacheProvider is not ITaggedCacheProvider taggedProvider)
        {
            return Result<bool>.Failure(new Error(
                "Cache.TagsNotSupported",
                $"The configured cache provider '{_cacheProvider.GetType().Name}' does not implement ITaggedCacheProvider."));
        }

        var result = await taggedProvider.RemoveByTagAsync(tag, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && _logger is not null)
        {
            LogCacheTagInvalidated(_logger, tag);
        }

        return result;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Skips null or whitespace entries in <paramref name="tags"/> and returns <see cref="Result{TValue}"/>
    /// containing <see langword="false"/> if any individual tag invalidation fails.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="tags"/> is <see langword="null"/>.</exception>
    public async Task<Result<bool>> InvalidateByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var allSucceeded = true;
        foreach (var tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            var result = await InvalidateByTagAsync(tag, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                allSucceeded = false;
            }
        }

        return Result<bool>.Success(allSucceeded);
    }
}
