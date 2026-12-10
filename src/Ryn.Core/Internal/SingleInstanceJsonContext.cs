using System.Text.Json.Serialization;

namespace Ryn.Core.Internal;

/// <summary>Source-generated JSON contract for the single-instance channel payload and event (AOT-safe).</summary>
[JsonSerializable(typeof(ForwardedLaunch))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SingleInstanceJsonContext : JsonSerializerContext;
