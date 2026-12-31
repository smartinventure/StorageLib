namespace StorageLib.Connectors;

/// <summary>What came back from rclone's control interface.</summary>
/// <param name="Payload">The JSON of a command that worked, otherwise null.</param>
/// <param name="IsRefused">rclone did answer, but the command failed. False when there was no answer in time.</param>
internal readonly record struct RcloneReply(string? Payload, bool IsRefused);
