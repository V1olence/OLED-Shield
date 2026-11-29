using System.Text.Json.Serialization;
using OledShield.Models;

namespace OledShield.Infrastructure;

/// <summary>
/// Compile-time System.Text.Json source generation context eliminating startup reflection metadata
/// and dynamic converter compilation while preserving the exact camelCase + string-enum JSON schema.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(DimmingProfile))]
internal sealed partial class OledShieldJsonContext : JsonSerializerContext;
