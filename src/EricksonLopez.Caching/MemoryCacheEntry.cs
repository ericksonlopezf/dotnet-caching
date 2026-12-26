// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;

namespace EricksonLopez.Caching;

internal sealed class MemoryCacheEntry
{
    public object? Value { get; }
    public DateTimeOffset CreatedAt { get; }
    public TimeSpan? SlidingExpiration { get; }
    public TimeSpan? FailSafeMaxStale { get; }
    private long _absoluteExpirationTicks;
    private long _lastAccessedAtTicks;

    public DateTimeOffset? AbsoluteExpiration
    {
        get
        {
            var ticks = Interlocked.Read(ref _absoluteExpirationTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
        internal set => Interlocked.Exchange(ref _absoluteExpirationTicks, value?.UtcTicks ?? 0);
    }

    public long LastAccessedAtTicks => Interlocked.Read(ref _lastAccessedAtTicks);

    public DateTimeOffset LastAccessedAt
    {
        get => new(Interlocked.Read(ref _lastAccessedAtTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _lastAccessedAtTicks, value.UtcTicks);
    }

    public MemoryCacheEntry(
        object? value,
        DateTimeOffset createdAt,
        DateTimeOffset? absoluteExpiration = null,
        TimeSpan? slidingExpiration = null,
        TimeSpan? failSafeMaxStale = null)
    {
        Value = value;
        CreatedAt = createdAt;
        _absoluteExpirationTicks = absoluteExpiration?.UtcTicks ?? 0;
        SlidingExpiration = slidingExpiration;
        FailSafeMaxStale = failSafeMaxStale;
        _lastAccessedAtTicks = createdAt.UtcTicks;
    }

    public bool IsExpired(DateTimeOffset now)
    {
        var absoluteTicks = Interlocked.Read(ref _absoluteExpirationTicks);
        if (absoluteTicks != 0 && now.UtcTicks >= absoluteTicks)
        {
            return true;
        }

        if (SlidingExpiration.HasValue && (now - LastAccessedAt) >= SlidingExpiration.Value)
        {
            return true;
        }

        return false;
    }

    public bool IsWithinStaleWindow(DateTimeOffset now)
    {
        if (!FailSafeMaxStale.HasValue)
        {
            return false;
        }

        var absoluteExpiration = AbsoluteExpiration;
        DateTimeOffset expirationBase;
        if (absoluteExpiration.HasValue && SlidingExpiration.HasValue)
        {
            var slidingExp = LastAccessedAt + SlidingExpiration.Value;
            expirationBase = absoluteExpiration.Value < slidingExp ? absoluteExpiration.Value : slidingExp;
        }
        else if (absoluteExpiration.HasValue)
        {
            expirationBase = absoluteExpiration.Value;
        }
        else if (SlidingExpiration.HasValue)
        {
            expirationBase = LastAccessedAt + SlidingExpiration.Value;
        }
        else
        {
            expirationBase = CreatedAt;
        }

        return now <= expirationBase + FailSafeMaxStale.Value;
    }
}
