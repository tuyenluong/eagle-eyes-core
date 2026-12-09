namespace EagleEyes.Client.Core.Playback;

/// <summary>One alarm row. <see cref="Cursor"/> is the event's unique, server-assigned id and is the dedupe key.</summary>
public sealed record AlarmEntry(
    ulong Cursor,
    string CameraId,
    string ClassLabel,
    DateTimeOffset TsUtc,
    NormalizedBox Box,
    TimeSpan Pts);

/// <summary>
/// Alarm list, newest first by ts_utc (ties: cursor descending, compared as the server uint64 cursor, never as text). Inserting a cursor
/// already present is ignored so a reconnect replay never doubles an entry. Not thread-safe.
/// </summary>
public sealed class AlarmList
{
    private readonly List<AlarmEntry> _entries = [];
    private readonly HashSet<ulong> _cursors = new();
    private readonly int? _maxEntries;

    public AlarmList(int? maxEntries = null)
    {
        if (maxEntries is { } m)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(m);
        }

        _maxEntries = maxEntries;
    }

    public int Count => _entries.Count;

    /// <summary>All entries, newest first.</summary>
    public IReadOnlyList<AlarmEntry> Entries => _entries;

    /// <summary>
    /// Adds the entry unless its cursor is already held. Returns false for a duplicate, or for an
    /// entry older than everything in a full list (it would be dropped at once).
    /// </summary>
    public bool Add(AlarmEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_cursors.Contains(entry.Cursor))
        {
            return false;
        }

        var index = _entries.FindIndex(e => Compare(entry, e) < 0);
        if (index < 0)
        {
            index = _entries.Count;
        }

        if (_maxEntries is { } max && index >= max)
        {
            return false;
        }

        _entries.Insert(index, entry);
        _cursors.Add(entry.Cursor);
        if (_maxEntries is { } cap && _entries.Count > cap)
        {
            _cursors.Remove(_entries[^1].Cursor);
            _entries.RemoveAt(_entries.Count - 1);
        }

        return true;
    }

    /// <summary>Adds many entries; returns how many were new.</summary>
    public int AddRange(IEnumerable<AlarmEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return entries.Count(Add);
    }

    /// <summary>Entries matching both filters, newest first. A null or empty set means all.</summary>
    public IReadOnlyList<AlarmEntry> Filter(IReadOnlySet<string>? cameraIds = null, IReadOnlySet<string>? classLabels = null) =>
        _entries
            .Where(e => (cameraIds is not { Count: > 0 } || cameraIds.Contains(e.CameraId)) &&
                        (classLabels is not { Count: > 0 } || classLabels.Contains(e.ClassLabel)))
            .ToList();

    public void Clear()
    {
        _entries.Clear();
        _cursors.Clear();
    }

    // Negative when a sorts before b (a is newer).
    private static int Compare(AlarmEntry a, AlarmEntry b)
    {
        var byTime = b.TsUtc.UtcDateTime.CompareTo(a.TsUtc.UtcDateTime);
        return byTime != 0 ? byTime : b.Cursor.CompareTo(a.Cursor);
    }
}
