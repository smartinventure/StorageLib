using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StorageLib.Abstractions;

namespace StorageLib.Connectors;

/// <summary>
/// Talks to the control interface of one rclone process over loopback: how much is still waiting to be uploaded, which a
/// shutdown has to ask before it stops the process, and whether what rclone remembers about its folders is still right.
/// </summary>
internal sealed class RcloneRemoteControl : IDisposable
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A folder with very many files takes some remotes a while.</summary>
    private static readonly TimeSpan ListingTimeout = TimeSpan.FromMinutes(2);

    // One client for the lifetime of the connection: a client per request exhausts sockets, which is the
    // reason handlers are meant to be shared. This one is private to a single loopback endpoint.
    private readonly HttpClient _client = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Uri _endpoint;
    private readonly string _authentication;
    private bool _isDisposed;

    public RcloneRemoteControl(int port, string username, string password)
    {
        _endpoint = new Uri($"http://127.0.0.1:{port}/");
        _authentication = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
    }

    public int Port => _endpoint.Port;

    /// <summary>
    /// Asks rclone's virtual filesystem what it still holds. Returns null when rclone cannot be reached or
    /// answers with something unexpected, which the caller has to treat as "cannot tell" rather than "nothing".
    /// </summary>
    public async Task<PendingUploadState?> GetPendingUploadsAsync(CancellationToken cancellationToken)
    {
        string? payload = await PostAsync("vfs/stats", cancellationToken).ConfigureAwait(false);
        if (payload is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (!document.RootElement.TryGetProperty("diskCache", out var diskCache))
            {
                // No disk cache in this mode means nothing can be waiting: the write went straight out.
                return PendingUploadState.None;
            }

            int queued = ReadCount(diskCache, "uploadsQueued");
            int uploading = ReadCount(diskCache, "uploadsInProgress");
            int errored = ReadCount(diskCache, "erroredFiles");
            return new PendingUploadState(queued + uploading, 0, errored);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Has rclone read the listing of the served folder in the background, so the first lookups after a mount
    /// find it in rclone's folder cache instead of each waiting for the remote. Only the top folder: reading
    /// all of a large cloud would cost thousands of requests. Returns false when rclone did not take it.
    /// </summary>
    public async Task<bool> WarmUpFolderCacheAsync(CancellationToken cancellationToken) =>
        await PostAsync("vfs/refresh?_async=true", cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// The same for every folder below, for a remote that lists them all in a few requests. rclone goes on answering
    /// while it reads. Returns false when rclone did not take it.
    /// </summary>
    public async Task<bool> ReadAllFoldersAheadAsync(CancellationToken cancellationToken) =>
        await PostAsync("vfs/refresh?recursive=true&_async=true", cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// Asks the remote about one file, past rclone's folder cache and without changing it. Returns null when there is no
    /// answer.
    /// </summary>
    /// <param name="target">The remote and folder that is served.</param>
    /// <param name="path">The path of the file below it, without a slash in front.</param>
    public async Task<RcloneFileState?> GetFileStateAsync(string target, string path, CancellationToken cancellationToken)
    {
        RcloneReply reply = await AskAboutAsync(target, path, isSingleFile: true, cancellationToken).ConfigureAwait(false);
        if (reply.IsRefused)
        {
            // Some remotes show a file in its folder but do not answer about it alone.
            reply = await AskAboutAsync(target, path, isSingleFile: false, cancellationToken).ConfigureAwait(false);
        }

        return reply.Payload is null ? null : ParseFileState(reply.Payload);
    }

    /// <param name="isSingleFile">Whether rclone asks for this one file; otherwise it looks for it in its folder.</param>
    private Task<RcloneReply> AskAboutAsync(string target, string path, bool isSingleFile, CancellationToken cancellationToken)
    {
        var question = new JsonObject
        {
            ["fs"] = target,
            ["remote"] = path,
            ["opt"] = new JsonObject { ["filesOnly"] = isSingleFile, ["noMimeType"] = true },
        };
        return PostAsync("operations/stat", isSingleFile ? AnswerTimeout : ListingTimeout, cancellationToken, question);
    }

    internal static RcloneFileState? ParseFileState(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("item", out var item))
            {
                return null;
            }

            if (item.ValueKind == JsonValueKind.Null)
            {
                return RcloneFileState.None;
            }

            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("IsDir", out var isFolder) && isFolder.ValueKind == JsonValueKind.True)
            {
                return RcloneFileState.None;
            }

            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("Size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out long bytes))
            {
                return null;
            }

            bool isDated = item.TryGetProperty("ModTime", out var date) && date.ValueKind == JsonValueKind.String;
            return new RcloneFileState(bytes, isDated && date.TryGetDateTimeOffset(out var modified) ? modified : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Has rclone read the folders these files or folders are in again before it answers the next question about them.
    /// Files waiting for their upload stay known. Returns false when rclone did not take it.
    /// </summary>
    public async Task<bool> ForgetAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var forgotten = new JsonObject();
        for (int index = 0; index < paths.Count; index++)
        {
            forgotten[$"file{index}"] = paths[index];
        }

        return (await PostAsync("vfs/forget", ListingTimeout, cancellationToken, forgotten).ConfigureAwait(false)).Payload is not null;
    }

    /// <summary>
    /// Has rclone read one folder again now. Unlike <see cref="ForgetAsync"/> this also finds a folder that is spelled
    /// differently on the remote. Returns false when it could not be read.
    /// </summary>
    /// <param name="folder">The path of the folder, empty for the one that is served.</param>
    public async Task<bool> ReadFolderAgainAsync(string folder, CancellationToken cancellationToken)
    {
        // The served folder has no name of its own; it is what rclone reads when none is given.
        var folders = new JsonObject();
        if (folder.Length > 0)
        {
            folders["dir"] = folder;
        }

        RcloneReply reply = await PostAsync("vfs/refresh", ListingTimeout, cancellationToken, folders).ConfigureAwait(false);
        return reply.Payload is not null && IsRefreshed(reply.Payload);
    }

    /// <summary>rclone reports success for the command even when the folder could not be read.</summary>
    internal static bool IsRefreshed(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("result", out var result)
                && result.ValueKind == JsonValueKind.Object
                && result.EnumerateObject().All(folder => folder.Value.ValueKind == JsonValueKind.String && folder.Value.GetString() == "OK");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _client.Dispose();
    }

    private static int ReadCount(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int count)
            ? count
            : 0;

    private async Task<string?> PostAsync(string command, CancellationToken cancellationToken) =>
        (await PostAsync(command, AnswerTimeout, cancellationToken).ConfigureAwait(false)).Payload;

    private async Task<RcloneReply> PostAsync(
        string command, TimeSpan timeout, CancellationToken cancellationToken, JsonObject? parameters = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, command));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _authentication);
            if (parameters is not null)
            {
                request.Content = new StringContent(parameters.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var response = await _client.SendAsync(request, limit.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? new RcloneReply(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false), IsRefused: false)
                : new RcloneReply(null, IsRefused: true);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            return default;
        }
    }
}
