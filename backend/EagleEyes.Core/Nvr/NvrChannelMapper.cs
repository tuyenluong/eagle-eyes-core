namespace EagleEyes.Core.Nvr;

/// <summary>A channel and the camera it feeds.</summary>
/// <param name="Channel">The NVR channel.</param>
/// <param name="Camera">The camera in our database.</param>
public sealed record NvrChannelMapping(NvrChannelId Channel, CameraId Camera);

/// <summary>The outcome of a channel import.</summary>
/// <param name="Mappings">The full mapping after the import: one entry per channel, no duplicates.</param>
/// <param name="Added">Mappings created by this import.</param>
/// <param name="Orphaned">
/// Existing mappings whose channel the NVR no longer lists. They are kept in <see cref="Mappings"/>:
/// dropping a camera because an NVR was briefly unreachable or reconfigured would lose its history.
/// </param>
public sealed record NvrImportResult(
    IReadOnlyList<NvrChannelMapping> Mappings,
    IReadOnlyList<NvrChannelMapping> Added,
    IReadOnlyList<NvrChannelMapping> Orphaned);

/// <summary>
/// Pure channel-to-camera mapping, with no database. A re-import of the same channels yields the
/// same mappings and adds nothing.
/// </summary>
/// <remarks>
/// The NVR Adapter note only requires that a re-import has no duplicates. The camera id given to a
/// new channel (<c>nvr-</c> plus the channel id, lower-cased by <see cref="CameraId"/>) is a proposal.
/// </remarks>
public static class NvrChannelMapper
{
    /// <summary>Merges the channels the NVR lists into the mappings that already exist.</summary>
    /// <param name="existing">Mappings already stored. An existing mapping is never changed.</param>
    /// <param name="channels">Channels the NVR lists now. A channel listed twice counts once.</param>
    /// <returns>The mapping after the import.</returns>
    /// <exception cref="ArgumentException">
    /// Two channels would take the same camera id, or <paramref name="existing"/> maps one channel
    /// or one camera twice.
    /// </exception>
    public static NvrImportResult Import(
        IReadOnlyCollection<NvrChannelMapping> existing,
        IReadOnlyCollection<NvrChannel> channels)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(channels);

        var byChannel = new Dictionary<NvrChannelId, NvrChannelMapping>();
        var usedCameras = new HashSet<CameraId>();
        var mappings = new List<NvrChannelMapping>();
        foreach (var mapping in existing)
        {
            if (!byChannel.TryAdd(mapping.Channel, mapping) || !usedCameras.Add(mapping.Camera))
            {
                throw new ArgumentException(
                    $"The existing mappings use channel '{mapping.Channel}' or camera '{mapping.Camera}' twice.",
                    nameof(existing));
            }

            mappings.Add(mapping);
        }

        var added = new List<NvrChannelMapping>();
        var listed = new HashSet<NvrChannelId>();
        foreach (var channel in channels)
        {
            listed.Add(channel.Id);
            if (byChannel.ContainsKey(channel.Id))
            {
                continue;
            }

            var camera = new CameraId("nvr-" + channel.Id.Value);
            if (!usedCameras.Add(camera))
            {
                throw new ArgumentException(
                    $"Channel '{channel.Id}' would take camera id '{camera}', which is already used.",
                    nameof(channels));
            }

            var created = new NvrChannelMapping(channel.Id, camera);
            byChannel.Add(channel.Id, created);
            mappings.Add(created);
            added.Add(created);
        }

        var orphaned = mappings.Where(m => !listed.Contains(m.Channel)).ToList();
        return new NvrImportResult(mappings, added, orphaned);
    }
}
