namespace EagleEyes.Core;

/// <summary>
/// Seam S6, the object store: snapshots and event clips, written over the S3 API and read back by
/// whoever holds a <c>clip_ref</c>. Independent of the backend, which is MinIO on site today but
/// deliberately swappable, "the S3 API is the contract, the vendor is not".
/// </summary>
/// <remarks>
/// Keys follow the layout <c>site/camera/event/clip</c> (D5), and a key is what a
/// <c>clip_ref</c> on an event holds. A write that fails is not fatal to the event: seam S6 says
/// "Clip write retried; the event still exists with an empty <c>clip_ref</c>".
/// </remarks>
public interface IObjectStore : ISeam
{
    /// <summary>The version of this seam contract that this build speaks.</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// Writes the content under the given key, replacing any object already there.
    /// </summary>
    /// <param name="key">Key in the <c>site/camera/event/clip</c> layout.</param>
    /// <param name="content">The bytes to store, read from the current position.</param>
    /// <param name="contentType">MIME type, for example <c>image/jpeg</c> or <c>video/mp4</c>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The key the object can be read back by, which is what goes in <c>clip_ref</c>.</returns>
    Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken);

    /// <summary>Opens an object for reading.</summary>
    /// <param name="key">The key, usually taken from an event's <c>clip_ref</c>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A stream the caller disposes, or null when there is no object under that key.</returns>
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken);
}
