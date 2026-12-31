using System.Text.Json;

namespace StorageLib.Connectors;

internal static class RcloneConfiguration
{
    private const int MinimumStartupTimeoutSeconds = 1;
    private const int MaximumStartupTimeoutSeconds = 300;
    private const int MaximumUploadDrainSeconds = 600;
    private const int MaximumDirectoryCacheSeconds = 86400;

    public static RcloneConnectionOptions Parse(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Rclone connection JSON is required.", nameof(connectionString));
        }

        try
        {
            return JsonSerializer.Deserialize(connectionString, RcloneJsonContext.Default.RcloneConnectionOptions)
                ?? throw new ArgumentException("Rclone connection JSON cannot be null.", nameof(connectionString));
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Rclone connection JSON is invalid.", nameof(connectionString), exception);
        }
    }

    public static void Validate(RcloneConnectionOptions options)
    {
        ValidateRemoteName(options.RemoteName);
        ValidateExistingFile(options.ConfigPath, nameof(options.ConfigPath));
        ValidateExistingFile(options.ExecutablePath, nameof(options.ExecutablePath));
        if (options.StartupTimeoutSeconds is < MinimumStartupTimeoutSeconds or > MaximumStartupTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.StartupTimeoutSeconds),
                $"Startup timeout must be between {MinimumStartupTimeoutSeconds} and {MaximumStartupTimeoutSeconds} seconds.");
        }

        if (options.CacheFolder.Length > 0 && !Path.IsPathFullyQualified(options.CacheFolder))
        {
            throw new ArgumentException(
                "An absolute folder path is required.",
                nameof(options.CacheFolder));
        }

        if (options.CacheMinimumFreeMegabytes < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.CacheMinimumFreeMegabytes),
                "The space the cache leaves free cannot be negative.");
        }

        if (options.UploadDrainTimeoutSeconds is < 0 or > MaximumUploadDrainSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.UploadDrainTimeoutSeconds),
                $"The upload drain timeout must be between 0 and {MaximumUploadDrainSeconds} seconds.");
        }

        if (options.DirectoryCacheSeconds is < 0 or > MaximumDirectoryCacheSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.DirectoryCacheSeconds),
                $"The folder cache time must be between 0 and {MaximumDirectoryCacheSeconds} seconds.");
        }
    }

    public static string BuildTarget(string remoteName, string? subpath)
    {
        ValidateRemoteName(remoteName);
        string normalized = NormalizeSubpath(subpath);
        return normalized.Length == 0 ? $"{remoteName}:" : $"{remoteName}:{normalized}";
    }

    public static string NormalizeSubpath(string? subpath)
    {
        if (string.IsNullOrWhiteSpace(subpath) || subpath == "/")
        {
            return string.Empty;
        }

        string normalized = subpath.Replace('\\', '/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (normalized.Contains('\0') ||
            normalized.Contains(':') ||
            segments.Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("The rclone subpath must be relative and cannot contain traversal.", nameof(subpath));
        }

        return string.Join('/', segments);
    }

    public static bool IsOwnableConfigPath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) &&
        File.Exists(path);

    private static void ValidateExistingFile(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("An absolute file path is required.", parameterName);
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The configured file does not exist.", path);
        }
    }

    private static void ValidateRemoteName(string remoteName)
    {
        if (string.IsNullOrWhiteSpace(remoteName) ||
            remoteName.Any(character =>
                !(char.IsLetterOrDigit(character) || character is '_' or '-' or '.' or ' ')))
        {
            throw new ArgumentException("The rclone remote name contains invalid characters.", nameof(remoteName));
        }
    }
}
