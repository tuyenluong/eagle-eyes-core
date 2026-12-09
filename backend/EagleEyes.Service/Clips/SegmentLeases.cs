namespace EagleEyes.Service.Clips;

/// <summary>
/// Registry of segment files that an in-flight clip cut is reading. The clip cutter takes a lease on the files
/// it reads; the retention pass deletes a file only through <see cref="TryDeleteUnleased"/>, so it never removes
/// a file under a cut. A file may be leased by several cuts at once; it is free when every lease is disposed.
/// </summary>
public sealed class SegmentLeases
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _counts = new(PathComparer);

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Takes a lease on the files; dispose the result when the cut has finished.</summary>
    /// <param name="paths">The segment files the cut reads.</param>
    /// <returns>The lease.</returns>
    public IDisposable Acquire(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var keys = paths.Select(Normalise).Distinct(PathComparer).ToList();
        lock (_gate)
        {
            foreach (var key in keys) _counts[key] = _counts.GetValueOrDefault(key) + 1;
        }

        return new Lease(this, keys);
    }

    /// <summary>True when a cut holds a lease on the file.</summary>
    /// <param name="path">The segment file.</param>
    /// <returns>Whether it is leased.</returns>
    public bool IsLeased(string path)
    {
        lock (_gate) return _counts.ContainsKey(Normalise(path));
    }

    /// <summary>Runs <paramref name="delete"/> only if the file is not leased. The check and the delete are atomic with respect to <see cref="Acquire"/>.</summary>
    /// <param name="path">The segment file.</param>
    /// <param name="delete">Deletes the file.</param>
    /// <returns>False when the file was leased and <paramref name="delete"/> was not run.</returns>
    public bool TryDeleteUnleased(string path, Action delete)
    {
        ArgumentNullException.ThrowIfNull(delete);
        lock (_gate)
        {
            if (_counts.ContainsKey(Normalise(path))) return false;
            delete();
            return true;
        }
    }

    private static string Normalise(string path) => Path.GetFullPath(path);

    private void Release(List<string> keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
            {
                if (!_counts.TryGetValue(key, out var n)) continue;
                if (n <= 1) _counts.Remove(key); else _counts[key] = n - 1;
            }
        }
    }

    private sealed class Lease(SegmentLeases owner, List<string> keys) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release(keys);
        }
    }
}
