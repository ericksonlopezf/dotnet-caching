// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;
using StackExchange.Redis;
using StackExchange.Redis.Profiling;

namespace EricksonLopez.Caching.Showcase.Support;

public sealed record ProductDto(int Id, string Name, decimal Price);

public sealed record UnregisteredAotDto(string Code);

public sealed class CustomCacheEntryOptions : CacheEntryOptions
{
    public static void CheckDuration(TimeSpan duration, string paramName) =>
        ValidateDuration(duration, paramName);
}

public static class ShowcasePrinter
{
    public static void PrintSection(string name)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n-- {name} --");
        Console.ResetColor();
    }

    public static void PrintOk(string message)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"  OK: {message}");
        Console.ResetColor();
    }

    public static void Assert(bool condition, string label)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"[ASSERTION FAILED] {label}");
        }
        Console.WriteLine($"  v {label}");
    }
}

public sealed class Base64CacheSerializer : ICacheSerializer
{
    public string Serialize<T>(T value)
    {
        var typeInfo = (JsonTypeInfo<T>)ShowcaseCacheJsonContext.Default.GetTypeInfo(typeof(T))!;
        var json = JsonSerializer.Serialize(value, typeInfo);
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
    }

    public T? Deserialize<T>(string value)
    {
        var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
        var typeInfo = (JsonTypeInfo<T>)ShowcaseCacheJsonContext.Default.GetTypeInfo(typeof(T))!;
        return JsonSerializer.Deserialize(json, typeInfo);
    }

    public byte[] SerializeToUtf8Bytes<T>(T value)
        => System.Text.Encoding.UTF8.GetBytes(Serialize(value));

    public T? DeserializeFromUtf8Bytes<T>(byte[] bytes)
        => Deserialize<T>(System.Text.Encoding.UTF8.GetString(bytes));
}

public sealed class CustomCacheInvalidator : ICacheInvalidator
{
    public Task<Result<bool>> InvalidateAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> InvalidateByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> InvalidateByPrefixesAsync(IEnumerable<string> prefixes, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> InvalidateByTagAsync(string tag, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> InvalidateByTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));
}

public sealed class NonTaggedCacheProvider : ICacheProvider
{
    public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<T?>.Success(default));

    public Task<Result<T>> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        => factory(cancellationToken).ContinueWith(t => Result<T>.Success(t.Result), TaskContinuationOptions.ExecuteSynchronously);

    public Task<Result<bool>> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(false));

    public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(false));
}

public sealed class MinimalCacheProvider : ICacheProvider
{
    public Task<Result<T?>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<T?>.Success(default));

    public Task<Result<T>> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory,
        CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        => factory(cancellationToken).ContinueWith(t => Result<T>.Success(t.Result), TaskContinuationOptions.ExecuteSynchronously);

    public Task<Result<bool>> SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> RemoveAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(false));

    public Task<Result<bool>> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(true));

    public Task<Result<bool>> ExistsAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(Result<bool>.Success(false));
}

public sealed class FakeConnectionMultiplexer : IConnectionMultiplexer, IAsyncDisposable
{
    public bool ThrowTimeoutOnGetDatabase { get; set; }
    public string Configuration => "localhost:6379,abortConnect=false";
    public string ClientName => "FakeClient";
    public int TimeoutMilliseconds => 5000;
    public long OperationCount => 0;
    public bool PreserveAsyncOrder { get => false; set { } }
    public bool IsConnected => false;
    public bool IsConnecting => false;
    public bool IncludeDetailInExceptions { get => false; set { } }
    public int StormLogThreshold { get => 0; set { } }
    public event EventHandler<RedisErrorEventArgs>? ErrorMessage { add { } remove { } }
    public event EventHandler<ConnectionFailedEventArgs>? ConnectionFailed { add { } remove { } }
    public event EventHandler<InternalErrorEventArgs>? InternalError { add { } remove { } }
    public event EventHandler<ConnectionFailedEventArgs>? ConnectionRestored { add { } remove { } }
    public event EventHandler<EndPointEventArgs>? ConfigurationChanged { add { } remove { } }
    public event EventHandler<EndPointEventArgs>? ConfigurationChangedBroadcast { add { } remove { } }
    event EventHandler<StackExchange.Redis.Maintenance.ServerMaintenanceEvent>? IConnectionMultiplexer.ServerMaintenanceEvent { add { } remove { } }
    public event EventHandler<HashSlotMovedEventArgs>? HashSlotMoved { add { } remove { } }
    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public void RegisterProfiler(Func<ProfilingSession?> profilingSessionProvider) { }
    public ServerCounters GetCounters() => new(null);
    public System.Net.EndPoint[] GetEndPoints(bool configuredOnly = false) => [];
    public IServer GetServer(string host, int port, object? asyncState = null) => throw new NotSupportedException();
    public IServer GetServer(string hostAndPort, object? asyncState = null) => throw new NotSupportedException();
    public IServer GetServer(System.Net.IPAddress host, int port) => throw new NotSupportedException();
    public IServer GetServer(System.Net.EndPoint endpoint, object? asyncState = null) => throw new NotSupportedException();
    public IServer GetServer(RedisKey key, object? asyncState = null, CommandFlags flags = CommandFlags.None) => throw new NotSupportedException();
    public IServer[] GetServers() => [];
    public Task<bool> ConfigureAsync(TextWriter? log = null) => Task.FromResult(false);
    public bool Configure(TextWriter? log = null) => false;
    public string GetStatus() => "Fake";
    public void GetStatus(TextWriter log) { }
    public void Close(bool allowCommandsToComplete = true) { }
    public Task CloseAsync(bool allowCommandsToComplete = true) => Task.CompletedTask;
    public bool TryGetVolatileConfiguration(out ConfigurationOptions cfg) { cfg = ConfigurationOptions.Parse(Configuration); return true; }
    public string GetStormLog() => string.Empty;
    public void ResetStormLog() { }
    public long PublishedMessageCount => 0;
    public void ExportConfiguration(TextWriter tw, ExportOptions options = 0) { }
    public void ExportConfiguration(Stream destination, ExportOptions options = 0) { }
    public IDatabase GetDatabase(int db = -1, object? asyncState = null) =>
        ThrowTimeoutOnGetDatabase
            ? throw new TimeoutException("Simulated Redis timeout for offline showcase.")
            : throw new NotSupportedException("FakeConnectionMultiplexer does not connect to a live Redis server.");
    public ISubscriber GetSubscriber(object? asyncState = null) => throw new NotSupportedException();
    public Task<IServer[]> SentinelGetReplicasAsync(string svc, CommandFlags flags = 0) => Task.FromResult(Array.Empty<IServer>());
    public Task<KeyValuePair<string, string>[]> SentinelGetSentinelAddressesAsync(string svc, CommandFlags flags = 0) => Task.FromResult(Array.Empty<KeyValuePair<string, string>>());
    public Task<IServer> SentinelGetMasterForAsync(string svc, CommandFlags flags = 0) => throw new NotSupportedException();
    public IServer SentinelGetMasterFor(string svc, CommandFlags flags = 0) => throw new NotSupportedException();
    public void Wait(Task task) => task.Wait();
    public T Wait<T>(Task<T> task) => task.Result;
    public void WaitAll(params Task[] tasks) => Task.WaitAll(tasks);
    public int HashSlot(RedisKey key) => 0;
    public int GetHashSlot(RedisKey key) => 0;
    public long PublishReconfigure(CommandFlags flags = CommandFlags.None) => 0;
    public Task<long> PublishReconfigureAsync(CommandFlags flags = CommandFlags.None) => Task.FromResult(0L);
    public void AddLibraryNameSuffix(string suffix) { }
    public override string ToString() => "FakeConnectionMultiplexer";
    public int HashSlot(RedisChannel channel) => throw new NotImplementedException();
}
