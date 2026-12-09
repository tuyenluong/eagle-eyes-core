using System.Security.Cryptography;
using System.Text;
using EagleEyes.Core.Nvr;

namespace EagleEyes.Service.Playback.Routing;

/// <summary>Settings of <see cref="NvrWindowCache"/>.</summary>
/// <param name="Directory">Where cached fMP4 files live. Must not be the recording volume's segment folder.</param>
/// <param name="MaxBytes">Cap on the total size of cached files.</param>
/// <param name="Expiry">How long a cached window stays valid after it was cached.</param>
public sealed record NvrWindowCacheOptions(string Directory, long MaxBytes, TimeSpan Expiry);

/// <summary>Thrown when one window alone is larger than the cache cap.</summary>
public sealed class NvrWindowTooLargeException(NvrChannelId channel, long sizeBytes, long maxBytes)
    : Exception($"The window of channel '{channel}' is {sizeBytes} bytes, over the cache cap of {maxBytes} bytes.")
{
    /// <summary>Size of the refused window.</summary>
    public long SizeBytes { get; } = sizeBytes;
}

/// <summary>
/// Short-lived cache of NVR windows fetched through <see cref="INvrAdapter.FetchWindowAsync"/>.
/// Total bytes on disk never exceed the cap: expired entries go first, then the oldest, before a
/// new window is admitted. A window that alone exceeds the cap is refused and its fetched file is deleted.
/// </summary>
/// <remarks>
/// PROPOSAL: the size of a window is known only after the adapter has written it, so the check is
/// after the fetch; the adapter's output is moved into the cache directory only if it fits. The
/// index is in memory; files left by a previous process are removed on construction.
/// </remarks>
public sealed class NvrWindowCache
{
    private readonly INvrAdapter _adapter;
    private readonly NvrWindowCacheOptions _options;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Entry> _entries = [];

    /// <summary>Creates the cache and clears stale files from its directory.</summary>
    public NvrWindowCache(INvrAdapter adapter, NvrWindowCacheOptions options, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxBytes);
        _adapter = adapter;
        _options = options;
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(options.Directory);
        foreach (var f in Directory.EnumerateFiles(options.Directory, "*.mp4"))
        {
            File.Delete(f);
        }
    }

    /// <summary>Total bytes currently held.</summary>
    public long TotalBytes
    {
        get
        {
            lock (_entries)
            {
                return _entries.Values.Sum(e => e.Size);
            }
        }
    }

    /// <summary>Returns the cached window, fetching it from the NVR on a miss.</summary>
    /// <exception cref="NvrWindowTooLargeException">The window alone exceeds the cap; nothing is kept.</exception>
    public async Task<NvrFetchedWindow> GetOrFetchAsync(NvrChannelId channel, NvrTimeRange range, CancellationToken cancellationToken)
    {
        var key = KeyOf(channel, range);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = _clock.GetUtcNow();
            EvictExpired(now);
            if (_entries.TryGetValue(key, out var hit) && File.Exists(hit.Path))
            {
                return new NvrFetchedWindow(channel, hit.Covered, hit.Path);
            }

            var fetched = await _adapter.FetchWindowAsync(channel, range, cancellationToken);
            var size = new FileInfo(fetched.Path).Length;
            if (size > _options.MaxBytes)
            {
                File.Delete(fetched.Path);
                throw new NvrWindowTooLargeException(channel, size, _options.MaxBytes);
            }

            while (TotalBytes + size > _options.MaxBytes)
            {
                Remove(_entries.OrderBy(e => e.Value.CachedAt).First().Key);
            }

            var target = Path.Combine(_options.Directory, key + ".mp4");
            File.Move(fetched.Path, target, overwrite: true);
            lock (_entries)
            {
                _entries[key] = new Entry(target, size, now, fetched.Range);
            }

            return new NvrFetchedWindow(channel, fetched.Range, target);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EvictExpired(DateTimeOffset now)
    {
        foreach (var k in _entries.Where(e => e.Value.CachedAt + _options.Expiry <= now).Select(e => e.Key).ToList())
        {
            Remove(k);
        }
    }

    private void Remove(string key)
    {
        if (_entries.TryGetValue(key, out var e))
        {
            File.Delete(e.Path);
            lock (_entries)
            {
                _entries.Remove(key);
            }
        }
    }

    private static string KeyOf(NvrChannelId channel, NvrTimeRange range) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{channel.Value}|{range.From.UtcTicks}|{range.To.UtcTicks}")));

    private sealed record Entry(string Path, long Size, DateTimeOffset CachedAt, NvrTimeRange Covered);
}
