// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NSubstitute;
using StackExchange.Redis;

namespace EricksonLopez.Caching.Redis.Tests;

/// <summary>
/// Thread-safe, TTL-aware, WRONGTYPE-enforcing in-memory Redis simulator backing <see cref="IConnectionMultiplexer"/>
/// and <see cref="IDatabase"/> for deterministic multi-node distributed cache and contract parity testing
/// without requiring an external Docker daemon.
/// </summary>
internal sealed class StatefulRedisSimulator
{
    private enum EntryKind
    {
        String,
        Set
    }

    private sealed class StoredEntry
    {
        public required EntryKind Kind { get; init; }
        public string? StringValue { get; set; }
        public HashSet<string>? SetMembers { get; init; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, StoredEntry> _store = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public IConnectionMultiplexer Multiplexer { get; } = Substitute.For<IConnectionMultiplexer>();
    public IDatabase Database { get; } = Substitute.For<IDatabase>();

    public StatefulRedisSimulator(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        Multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(Database);
        ConfigureDatabase();
    }

    public int RawKeyCount
    {
        get
        {
            lock (_sync)
            {
                PurgeExpiredLocked();
                return _store.Count;
            }
        }
    }

    public bool RawKeyExists(string fullKey)
    {
        lock (_sync)
        {
            return TryGetLiveEntryLocked(fullKey, out _);
        }
    }

    public TimeSpan? RawKeyTtl(string fullKey)
    {
        lock (_sync)
        {
            if (!TryGetLiveEntryLocked(fullKey, out var entry) || !entry.ExpiresAt.HasValue)
            {
                return null;
            }

            return entry.ExpiresAt.Value - _timeProvider.GetUtcNow();
        }
    }

    private void ConfigureDatabase()
    {
        // StringGetAsync (single key)
        Database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(StringGetSingle(ci.ArgAt<RedisKey>(0).ToString())));

        // StringGetAsync (batch)
        Database.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                var keys = ci.ArgAt<RedisKey[]>(0);
                var results = new RedisValue[keys.Length];
                for (var i = 0; i < keys.Length; i++)
                {
                    results[i] = StringGetSingle(keys[i].ToString());
                }

                return Task.FromResult(results);
            });

        // StringSetAsync overloads (StackExchange.Redis has 4-, 5-, and 6-parameter overloads depending on version)
        Database.StringSetAsync(
            Arg.Any<RedisKey>(),
            Arg.Any<RedisValue>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<bool>(),
            Arg.Any<When>(),
            Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(StringSetInternal(
                ci.ArgAt<RedisKey>(0).ToString(),
                ci.ArgAt<RedisValue>(1),
                ci.ArgAt<TimeSpan?>(2),
                ci.ArgAt<bool>(3),
                ci.ArgAt<When>(4))));

        Database.StringSetAsync(
            Arg.Any<RedisKey>(),
            Arg.Any<RedisValue>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<When>(),
            Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(StringSetInternal(
                ci.ArgAt<RedisKey>(0).ToString(),
                ci.ArgAt<RedisValue>(1),
                ci.ArgAt<TimeSpan?>(2),
                keepTtl: false,
                ci.ArgAt<When>(3))));

        Database.StringSetAsync(
            Arg.Any<RedisKey>(),
            Arg.Any<RedisValue>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<When>())
            .Returns(ci => Task.FromResult(StringSetInternal(
                ci.ArgAt<RedisKey>(0).ToString(),
                ci.ArgAt<RedisValue>(1),
                ci.ArgAt<TimeSpan?>(2),
                keepTtl: false,
                ci.ArgAt<When>(3))));

        // KeyExistsAsync
        Database.KeyExistsAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                lock (_sync)
                {
                    return Task.FromResult(TryGetLiveEntryLocked(ci.ArgAt<RedisKey>(0).ToString(), out _));
                }
            });

        // KeyDeleteAsync (single)
        Database.KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                lock (_sync)
                {
                    var key = ci.ArgAt<RedisKey>(0).ToString();
                    var existed = TryGetLiveEntryLocked(key, out _);
                    _store.Remove(key);
                    return Task.FromResult(existed);
                }
            });

        // KeyDeleteAsync (batch)
        Database.KeyDeleteAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                lock (_sync)
                {
                    var keys = ci.ArgAt<RedisKey[]>(0);
                    long deleted = 0;
                    foreach (var rk in keys)
                    {
                        var key = rk.ToString();
                        if (TryGetLiveEntryLocked(key, out _))
                        {
                            _store.Remove(key);
                            deleted++;
                        }
                    }

                    return Task.FromResult(deleted);
                }
            });

        // KeyExpireAsync
        Database.KeyExpireAsync(Arg.Any<RedisKey>(), Arg.Any<TimeSpan?>(), Arg.Any<ExpireWhen>(), Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(KeyExpireInternal(ci.ArgAt<RedisKey>(0).ToString(), ci.ArgAt<TimeSpan?>(1))));

        Database.KeyExpireAsync(Arg.Any<RedisKey>(), Arg.Any<TimeSpan?>(), Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(KeyExpireInternal(ci.ArgAt<RedisKey>(0).ToString(), ci.ArgAt<TimeSpan?>(1))));

        // KeyTimeToLiveAsync
        Database.KeyTimeToLiveAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(RawKeyTtl(ci.ArgAt<RedisKey>(0).ToString())));

        // SetAddAsync (single)
        Database.SetAddAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                lock (_sync)
                {
                    var set = GetOrCreateSetLocked(ci.ArgAt<RedisKey>(0).ToString());
                    return Task.FromResult(set.Add(ci.ArgAt<RedisValue>(1).ToString()));
                }
            });

        // SetAddAsync (batch)
        Database.SetAddAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                lock (_sync)
                {
                    var set = GetOrCreateSetLocked(ci.ArgAt<RedisKey>(0).ToString());
                    long added = 0;
                    foreach (var v in ci.ArgAt<RedisValue[]>(1))
                    {
                        if (set.Add(v.ToString()))
                        {
                            added++;
                        }
                    }

                    return Task.FromResult(added);
                }
            });

        // SetRemoveAsync
        Database.SetRemoveAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                lock (_sync)
                {
                    var key = ci.ArgAt<RedisKey>(0).ToString();
                    if (!TryGetLiveEntryLocked(key, out var entry))
                    {
                        return Task.FromResult(false);
                    }

                    if (entry.Kind != EntryKind.Set)
                    {
                        throw CreateWrongTypeException();
                    }

                    var removed = entry.SetMembers!.Remove(ci.ArgAt<RedisValue>(1).ToString());
                    if (entry.SetMembers.Count == 0)
                    {
                        _store.Remove(key);
                    }

                    return Task.FromResult(removed);
                }
            });

        // SetMembersAsync
        Database.SetMembersAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci =>
            {
                lock (_sync)
                {
                    var key = ci.ArgAt<RedisKey>(0).ToString();
                    if (!TryGetLiveEntryLocked(key, out var entry))
                    {
                        return Task.FromResult(Array.Empty<RedisValue>());
                    }

                    if (entry.Kind != EntryKind.Set)
                    {
                        throw CreateWrongTypeException();
                    }

                    return Task.FromResult(entry.SetMembers!.Select(m => (RedisValue)m).ToArray());
                }
            });

        // ScriptEvaluateAsync
        Database.ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]?>(),
            Arg.Any<RedisValue[]?>(),
            Arg.Any<CommandFlags>())
            .Returns(ci => Task.FromResult(EvaluateLuaScript(
                ci.ArgAt<string>(0),
                ci.ArgAt<RedisKey[]?>(1) ?? [],
                ci.ArgAt<RedisValue[]?>(2) ?? [])));
    }

    private RedisValue StringGetSingle(string key)
    {
        lock (_sync)
        {
            if (!TryGetLiveEntryLocked(key, out var entry))
            {
                return RedisValue.Null;
            }

            if (entry.Kind != EntryKind.String)
            {
                throw CreateWrongTypeException();
            }

            return entry.StringValue is null ? RedisValue.Null : (RedisValue)entry.StringValue;
        }
    }

    private bool StringSetInternal(string key, RedisValue value, TimeSpan? expiry, bool keepTtl, When when)
    {
        lock (_sync)
        {
            var exists = TryGetLiveEntryLocked(key, out var existing);
            if (when == When.NotExists && exists)
            {
                return false;
            }

            if (when == When.Exists && !exists)
            {
                return false;
            }

            DateTimeOffset? expiresAt = keepTtl && exists
                ? existing!.ExpiresAt
                : expiry.HasValue
                    ? _timeProvider.GetUtcNow().Add(expiry.Value)
                    : null;

            // In real Redis, SET overwrites the key regardless of its previous type (e.g. overwriting a SET with a STRING)
            _store[key] = new StoredEntry
            {
                Kind = EntryKind.String,
                StringValue = value.IsNull ? string.Empty : value.ToString(),
                ExpiresAt = expiresAt
            };
            return true;
        }
    }

    private bool KeyExpireInternal(string key, TimeSpan? expiry)
    {
        lock (_sync)
        {
            if (!TryGetLiveEntryLocked(key, out var entry))
            {
                return false;
            }

            if (!expiry.HasValue)
            {
                entry.ExpiresAt = null;
                return true;
            }

            if (expiry.Value <= TimeSpan.Zero)
            {
                _store.Remove(key);
                return true;
            }

            entry.ExpiresAt = _timeProvider.GetUtcNow().Add(expiry.Value);
            return true;
        }
    }

    private HashSet<string> GetOrCreateSetLocked(string key)
    {
        if (TryGetLiveEntryLocked(key, out var entry))
        {
            if (entry.Kind != EntryKind.Set)
            {
                throw CreateWrongTypeException();
            }

            return entry.SetMembers!;
        }

        var members = new HashSet<string>(StringComparer.Ordinal);
        _store[key] = new StoredEntry
        {
            Kind = EntryKind.Set,
            SetMembers = members
        };
        return members;
    }

    private RedisResult EvaluateLuaScript(string script, RedisKey[] keys, RedisValue[] values)
    {
        lock (_sync)
        {
            PurgeExpiredLocked();

            // 1. UnlockLuaScript
            if (script.Contains("redis.call('GET', KEYS[1]) == ARGV[1]", StringComparison.Ordinal))
            {
                var lockKey = keys[0].ToString();
                var expectedToken = values[0].ToString();
                if (TryGetLiveEntryLocked(lockKey, out var entry) &&
                    entry.Kind == EntryKind.String &&
                    string.Equals(entry.StringValue, expectedToken, StringComparison.Ordinal))
                {
                    _store.Remove(lockKey);
                    return RedisResult.Create((RedisValue)1L);
                }

                return RedisResult.Create((RedisValue)0L);
            }

            // 2. PrefixDeletionLuaScript
            if (script.Contains("'SCAN'", StringComparison.Ordinal))
            {
                var globPrefix = values[0].ToString() + "*";
                var regex = GlobToRegex(globPrefix);
                var matchedKeys = _store.Keys.Where(k => regex.IsMatch(k)).ToList();

                var skipsLock = script.Contains(":__lock", StringComparison.Ordinal);
                var skipsTags = script.Contains(":__tags", StringComparison.Ordinal);
                var skipsSliding = script.Contains(":__sliding", StringComparison.Ordinal);
                var checksStringType = script.Contains("'TYPE'", StringComparison.Ordinal) &&
                                       script.Contains("'string'", StringComparison.Ordinal);
                var cleansCompanions = script.Contains(".. ':__sliding'", StringComparison.Ordinal);

                long deleted = 0;
                foreach (var k in matchedKeys)
                {
                    if (!_store.TryGetValue(k, out var entry))
                    {
                        continue;
                    }

                    if (skipsLock && k.EndsWith(":__lock", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (skipsTags && k.EndsWith(":__tags", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (skipsSliding && k.EndsWith(":__sliding", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (checksStringType && entry.Kind != EntryKind.String)
                    {
                        continue;
                    }

                    if (_store.Remove(k))
                    {
                        deleted++;
                    }

                    if (cleansCompanions)
                    {
                        _store.Remove(k + ":__sliding");
                        _store.Remove(k + ":__tags");
                    }
                }

                return RedisResult.Create((RedisValue)deleted);
            }

            // 3. TagDeletionLuaScript
            if (script.Contains("'SMEMBERS'", StringComparison.Ordinal))
            {
                var tagKey = keys[0].ToString();
                var cleansCompanions = script.Contains(".. ':__sliding'", StringComparison.Ordinal);
                var checksReverseTag = script.Contains("'SISMEMBER'", StringComparison.Ordinal) && values.Length > 0 && !values[0].IsNull;
                var expectedTag = checksReverseTag ? values[0].ToString() : null;
                long deleted = 0;

                if (TryGetLiveEntryLocked(tagKey, out var tagEntry))
                {
                    if (tagEntry.Kind != EntryKind.Set)
                    {
                        throw CreateWrongTypeException();
                    }

                    foreach (var member in tagEntry.SetMembers!.ToList())
                    {
                        if (expectedTag is not null)
                        {
                            if (!TryGetLiveEntryLocked(member + ":__tags", out var reverseEntry) ||
                                reverseEntry.Kind != EntryKind.Set ||
                                reverseEntry.SetMembers is null ||
                                !reverseEntry.SetMembers.Contains(expectedTag))
                            {
                                continue;
                            }
                        }

                        if (_store.Remove(member))
                        {
                            deleted++;
                        }

                        if (cleansCompanions)
                        {
                            _store.Remove(member + ":__sliding");
                            _store.Remove(member + ":__tags");
                        }
                    }

                    _store.Remove(tagKey);
                }

                return RedisResult.Create((RedisValue)deleted);
            }

            throw new NotSupportedException($"Unsupported Lua script in StatefulRedisSimulator: {script}");
        }
    }

    private static Regex GlobToRegex(string redisGlob)
    {
        // Convert Redis glob pattern (supporting \*, \?, \[, \], \\ and unescaped *) to Regex
        var pattern = "^";
        for (var i = 0; i < redisGlob.Length; i++)
        {
            var c = redisGlob[i];
            if (c == '\\' && i + 1 < redisGlob.Length)
            {
                pattern += Regex.Escape(redisGlob[++i].ToString());
            }
            else if (c == '*')
            {
                pattern += ".*";
            }
            else if (c == '?')
            {
                pattern += ".";
            }
            else
            {
                pattern += Regex.Escape(c.ToString());
            }
        }

        pattern += "$";
        return new Regex(pattern, RegexOptions.CultureInvariant);
    }

    private bool TryGetLiveEntryLocked(string key, out StoredEntry entry)
    {
        if (_store.TryGetValue(key, out var found))
        {
            if (found.ExpiresAt.HasValue && _timeProvider.GetUtcNow() >= found.ExpiresAt.Value)
            {
                _store.Remove(key);
                entry = null!;
                return false;
            }

            entry = found;
            return true;
        }

        entry = null!;
        return false;
    }

    private void PurgeExpiredLocked()
    {
        var now = _timeProvider.GetUtcNow();
        var expired = _store
            .Where(kvp => kvp.Value.ExpiresAt.HasValue && now >= kvp.Value.ExpiresAt.Value)
            .Select(kvp => kvp.Key)
            .ToList();
        foreach (var k in expired)
        {
            _store.Remove(k);
        }
    }

    private static RedisException CreateWrongTypeException() =>
        new("WRONGTYPE Operation against a key holding the wrong kind of value");
}
