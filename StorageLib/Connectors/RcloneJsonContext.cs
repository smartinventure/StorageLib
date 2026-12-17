using System.Text.Json.Serialization;

namespace StorageLib.Connectors;

/// <summary>
/// Source-generated JSON for the rclone connection string. Reflection-based System.Text.Json is switched off in
/// Native AOT applications, where parsing the connection string with it failed before anything else ran.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RcloneConnectionOptions))]
internal sealed partial class RcloneJsonContext : JsonSerializerContext
{
}
