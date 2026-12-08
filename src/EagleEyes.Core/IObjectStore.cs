namespace EagleEyes.Core;

/// <summary>
/// The object store seam: stores snapshots and clips by key, independent of the backend (S3, MinIO, disk).
/// </summary>
public interface IObjectStore
{
    /// <summary>Writes the content under the given key, replacing any existing object.</summary>
    Task PutAsync(string key, Stream content, CancellationToken cancellationToken);

    /// <summary>Opens the object for reading, or returns null if the key does not exist.</summary>
    Task<Stream?> GetAsync(string key, CancellationToken cancellationToken);
}
