using EagleEyes.Core;

namespace EagleEyes.Service.Clips;

/// <summary>
/// An <see cref="IObjectStore"/> over a folder. Keys are relative, slash-separated paths in the
/// <c>site/camera/event/clip</c> layout; a key that is empty, rooted or leaves the root is rejected.
/// </summary>
public sealed class FilesystemObjectStore : IObjectStore
{
    private readonly string _root;

    /// <summary>Creates the store rooted at a folder, which is created when missing.</summary>
    /// <param name="root">The root folder.</param>
    public FilesystemObjectStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(_root);
    }

    /// <inheritdoc />
    public SeamVersion Version => new(IObjectStore.CurrentVersion);

    /// <inheritdoc />
    public async Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }

        return key;
    }

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = Resolve(key);
        if (!File.Exists(path)) return Task.FromResult<Stream?>(null);
        try
        {
            return Task.FromResult<Stream?>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true));
        }
        catch (FileNotFoundException)
        {
            return Task.FromResult<Stream?>(null);
        }
        catch (DirectoryNotFoundException)
        {
            return Task.FromResult<Stream?>(null);
        }
    }

    private string Resolve(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("The key is empty.", nameof(key));
        if (Path.IsPathRooted(key) || key[0] is '/' or '\\')
            throw new ArgumentException("The key must be relative.", nameof(key));
        var full = Path.GetFullPath(Path.Combine(_root, key.Replace('\\', '/')));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("The key leaves the store root.", nameof(key));
        return full;
    }
}
