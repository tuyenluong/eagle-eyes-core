using EagleEyes.Core.Nvr;
using EagleEyes.Service.Playback.Routing;

namespace EagleEyes.Service.Playback;

/// <summary>
/// Resolves the NVR adapter and its window cache for the playback endpoint. The adapter is optional:
/// today none is registered, so <see cref="Adapter"/> and <see cref="Cache"/> are null and an NVR-mode
/// request fails cleanly.
/// </summary>
public sealed class NvrPlayback
{
    // PROPOSAL: defaults until the cache is configured from settings.
    private static NvrWindowCacheOptions DefaultOptions() =>
        new(Path.Combine(Path.GetTempPath(), "eagleeyes-nvr-cache"), 2L * 1024 * 1024 * 1024, TimeSpan.FromMinutes(10));

    /// <summary>Creates the holder.</summary>
    public NvrPlayback(IServiceProvider services)
    {
        Adapter = services.GetService(typeof(INvrAdapter)) as INvrAdapter;
        if (Adapter is not null)
        {
            var options = services.GetService(typeof(NvrWindowCacheOptions)) as NvrWindowCacheOptions ?? DefaultOptions();
            Cache = new NvrWindowCache(Adapter, options, services.GetService(typeof(TimeProvider)) as TimeProvider);
        }
    }

    /// <summary>The registered adapter, or null.</summary>
    public INvrAdapter? Adapter { get; }

    /// <summary>The window cache over <see cref="Adapter"/>, or null.</summary>
    public NvrWindowCache? Cache { get; }
}
