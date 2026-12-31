namespace StorageLib.Abstractions;

/// <summary>
/// A storage that remembers size and date of its files for a while, and can be told to look again. Whoever is about to
/// replace a file needs that: a change somebody else has made in the meantime would otherwise stay unseen and be lost.
/// </summary>
public interface IFileInfoRefresher
{
    /// <summary>
    /// Makes sure that the next question about the file is answered with what the backend has now, also when the file
    /// is new or gone. Costs one request to the backend while nothing has changed.
    /// </summary>
    /// <exception cref="IOException">The backend did not answer, so what is remembered may be outdated. It is kept.</exception>
    Task RefreshFileInfoAsync(string filePath, CancellationToken cancellationToken = default);
}
