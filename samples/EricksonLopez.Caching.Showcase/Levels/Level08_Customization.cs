// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Showcase.Support;

namespace EricksonLopez.Caching.Showcase.Levels;

public sealed class Level08_Customization : ILevel
{
    public int LevelNumber => 8;
    public string Title => "Custom Implementations, AOT Serializers & OTel Diagnostics";

    public Task RunAsync()
    {
        ShowcasePrinter.PrintSection("Level 8 - Custom Implementations & Diagnostics");

        // SystemTextJsonCacheSerializer.Default
        var def = SystemTextJsonCacheSerializer.Default;
        ShowcasePrinter.Assert(def is not null, "SystemTextJsonCacheSerializer.Default");

        var obj = new ProductDto(42, "Monitor", 299.99m);
        var json = def!.Serialize(obj);
        ShowcasePrinter.Assert(!string.IsNullOrEmpty(json), "Serialize<T>");
        var des = def.Deserialize<ProductDto>(json);
        ShowcasePrinter.Assert(des is not null && des.Id == 42, "Deserialize<T>");
        var bytes = def.SerializeToUtf8Bytes(obj);
        ShowcasePrinter.Assert(bytes.Length > 0, "SerializeToUtf8Bytes<T>");
        var fromBytes = def.DeserializeFromUtf8Bytes<ProductDto>(bytes);
        ShowcasePrinter.Assert(fromBytes is not null && fromBytes.Name == "Monitor", "DeserializeFromUtf8Bytes<T>");

        // SystemTextJsonCacheSerializer with custom JsonSerializerOptions
        var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var custom = new SystemTextJsonCacheSerializer(opts);
        var cj = custom.Serialize(obj);
        ShowcasePrinter.Assert(cj.Contains("\"id\""), $"CamelCase serialization: {cj}");

        // SystemTextJsonCacheSerializer with Native AOT JsonSerializerContext
        var aotSer = new SystemTextJsonCacheSerializer(ShowcaseCacheJsonContext.Default);
        var aotJson = aotSer.Serialize(obj);
        ShowcasePrinter.Assert(aotSer.Deserialize<ProductDto>(aotJson)?.Id == 42, "AOT JsonSerializerContext string round-trip");
        try
        {
            _ = aotSer.Serialize(new UnregisteredAotDto("X-1"));
            ShowcasePrinter.Assert(false, "Expected InvalidOperationException for unregistered AOT type");
        }
        catch (InvalidOperationException)
        {
            ShowcasePrinter.Assert(true, "SystemTextJsonCacheSerializer rejects unregistered AOT type explicitly");
        }

        // Custom ICacheSerializer implementation
        ICacheSerializer b64 = new Base64CacheSerializer();
        var enc = b64.Serialize("HelloCache");
        ShowcasePrinter.Assert(b64.Deserialize<string>(enc) == "HelloCache", "Custom ICacheSerializer string round-trip");
        var encB = b64.SerializeToUtf8Bytes("TestBytes");
        ShowcasePrinter.Assert(b64.DeserializeFromUtf8Bytes<string>(encB) == "TestBytes", "Custom ICacheSerializer bytes round-trip");

        // CacheDiagnostics - constants, IncludeSensitiveKeyTags PII redaction & ActivityListener
        ShowcasePrinter.Assert(CacheDiagnostics.MeterName == "EricksonLopez.Caching", "MeterName");
        ShowcasePrinter.Assert(CacheDiagnostics.ActivitySourceName == "EricksonLopez.Caching", "ActivitySourceName");
        ShowcasePrinter.Assert(CacheDiagnostics.ActivitySource is not null, "ActivitySource property");
        ShowcasePrinter.Assert(CacheDiagnostics.ActivitySource!.Name == "EricksonLopez.Caching", "ActivitySource.Name");
        ShowcasePrinter.Assert(!CacheDiagnostics.IncludeSensitiveKeyTags, "IncludeSensitiveKeyTags defaults to false (PII redacted)");

        using (var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CacheDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        })
        {
            ActivitySource.AddActivityListener(listener);

            using var redactedAct = CacheDiagnostics.StartActivity("get", "memory", "pii:user@example.com");
            ShowcasePrinter.Assert(redactedAct?.GetTagItem("cache.key")?.ToString() == "[redacted]",
                "StartActivity redacts cache.key when IncludeSensitiveKeyTags is false");

            using var explicitRawAct = CacheDiagnostics.StartActivity("get", "memory", "catalog:sku:1", includeSensitiveKey: true);
            ShowcasePrinter.Assert(explicitRawAct?.GetTagItem("cache.key")?.ToString() == "catalog:sku:1",
                "StartActivity includeSensitiveKey=true emits raw cache.key");

            CacheDiagnostics.IncludeSensitiveKeyTags = true;
            try
            {
                using var globalRawAct = CacheDiagnostics.StartActivity("set", "memory", "catalog:sku:2");
                ShowcasePrinter.Assert(globalRawAct?.GetTagItem("cache.key")?.ToString() == "catalog:sku:2",
                    "IncludeSensitiveKeyTags=true emits raw cache.key");
            }
            finally
            {
                CacheDiagnostics.IncludeSensitiveKeyTags = false;
            }
        }

        // RecordHit
        CacheDiagnostics.RecordHit("memory");
        CacheDiagnostics.RecordHit("memory", "L1");
        CacheDiagnostics.RecordHit("redis", "L2");
        CacheDiagnostics.RecordHit("hybrid", "get_or_create");

        // RecordMiss
        CacheDiagnostics.RecordMiss("memory");
        CacheDiagnostics.RecordMiss("redis", "get");

        // RecordStampedePrevented
        CacheDiagnostics.RecordStampedePrevented("memory");
        CacheDiagnostics.RecordStampedePrevented("redis");

        // RecordEviction - all reason codes used in the library
        CacheDiagnostics.RecordEviction("memory", "expired");
        CacheDiagnostics.RecordEviction("memory", "capacity_compaction", 10);
        CacheDiagnostics.RecordEviction("memory", "prefix", 5);
        CacheDiagnostics.RecordEviction("memory", "tag", 3);
        CacheDiagnostics.RecordEviction("memory", "explicit");
        CacheDiagnostics.RecordEviction("memory", "explicit_bulk", 20);
        CacheDiagnostics.RecordEviction("memory", "expired_sweep", 7);
        CacheDiagnostics.RecordEviction("memory", "noop", 0);

        // RecordError - all known error codes
        CacheDiagnostics.RecordError("memory", "FACTORY_FAILED");
        CacheDiagnostics.RecordError("redis", "CONNECTION_FAILED");
        CacheDiagnostics.RecordError("redis", "DESERIALIZATION_FAILED");
        CacheDiagnostics.RecordError("hybrid", "L2_GET_FAILED");
        CacheDiagnostics.RecordError("hybrid", "L2_SET_FAILED");
        CacheDiagnostics.RecordError("hybrid", "L2_RECHECK_FAILED");
        CacheDiagnostics.RecordError("hybrid", "L2_TAG_REMOVE_FAILED");
        CacheDiagnostics.RecordError("hybrid", "FAIL_OPEN_MISS");

        ShowcasePrinter.Assert(true, "All CacheDiagnostics methods exercised");
        ShowcasePrinter.PrintOk("Level 8 complete");
        return Task.CompletedTask;
    }
}
