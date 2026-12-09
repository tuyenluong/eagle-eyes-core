using EagleEyes.Core;

namespace EagleEyes.Service.Clips;

/// <summary>Whether one artefact of an event can be read.</summary>
public enum ArtefactState
{
    /// <summary>The event has no reference yet.</summary>
    NotSet,

    /// <summary>The reference is set and the object exists.</summary>
    Present,

    /// <summary>The reference is set but the object is gone.</summary>
    Missing,
}

/// <summary>The answer for one artefact.</summary>
/// <param name="State">Whether it is set, present or missing.</param>
/// <param name="Key">The object key, or null when <see cref="ArtefactState.NotSet"/>.</param>
/// <param name="SizeBytes">The size when present and the store's stream reports one.</param>
public sealed record ArtefactStatus(ArtefactState State, string? Key, long? SizeBytes);

/// <summary>The answer for an event's clip and the snapshot stored next to it.</summary>
/// <param name="Clip">The clip.</param>
/// <param name="Snapshot">The snapshot.</param>
public sealed record ClipArtefacts(ArtefactStatus Clip, ArtefactStatus Snapshot);

/// <summary>Resolves an event's clip reference against the object store, so a lost file shows as missing.</summary>
/// <param name="store">The object store; the only way objects are looked at.</param>
public sealed class ClipArtefactResolver(IObjectStore store)
{
    /// <summary>The file name of the snapshot, which the worker stores in the same folder as the clip.</summary>
    public const string SnapshotFileName = "snapshot.jpg";

    /// <summary>Resolves the clip and the snapshot beside it.</summary>
    /// <param name="clipRef">The event row's clip reference; null or empty when not set.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The state of both artefacts. The snapshot is NotSet when the clip reference is.</returns>
    public async Task<ClipArtefacts> ResolveAsync(string? clipRef, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(clipRef))
        {
            var none = new ArtefactStatus(ArtefactState.NotSet, null, null);
            return new ClipArtefacts(none, none);
        }

        var slash = clipRef.LastIndexOf('/');
        var snapshotKey = (slash >= 0 ? clipRef[..(slash + 1)] : string.Empty) + SnapshotFileName;
        var clip = await CheckAsync(clipRef, cancellationToken).ConfigureAwait(false);
        var snapshot = await CheckAsync(snapshotKey, cancellationToken).ConfigureAwait(false);
        return new ClipArtefacts(clip, snapshot);
    }

    private async Task<ArtefactStatus> CheckAsync(string key, CancellationToken ct)
    {
        await using var stream = await store.OpenReadAsync(key, ct).ConfigureAwait(false);
        if (stream is null) return new ArtefactStatus(ArtefactState.Missing, key, null);
        return new ArtefactStatus(ArtefactState.Present, key, stream.CanSeek ? stream.Length : null);
    }
}
