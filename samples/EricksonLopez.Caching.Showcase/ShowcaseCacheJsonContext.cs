// Copyright © Erickson Lopez. MIT License.
using System.Text.Json.Serialization;
using EricksonLopez.Caching.Showcase.Support;

namespace EricksonLopez.Caching.Showcase;

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(ProductDto))]
internal sealed partial class ShowcaseCacheJsonContext : JsonSerializerContext
{
}
