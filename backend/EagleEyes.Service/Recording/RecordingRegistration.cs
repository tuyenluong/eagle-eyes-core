using EagleEyes.Core;
using EagleEyes.Service.Cameras;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Recording;

/// <summary>Wires the recorder (seam S4) up. One call, so Program.cs stays a list of seams.</summary>
public static class RecordingRegistration
{
    /// <summary>Registers the options, the process launcher, the gap sink, the recorder and the hosted service that runs it.</summary>
    /// <param name="services">The container.</param>
    /// <param name="configuration">Where the "Recording" section comes from.</param>
    /// <returns>The container, for chaining.</returns>
    /// <remarks>
    /// The gap sink needs <c>DbContextOptions&lt;EagleEyesDbContext&gt;</c>, which the event consumer
    /// registration provides; call this after it.
    /// </remarks>
    public static IServiceCollection AddRecorder(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<RecordingOptions>(configuration.GetSection(RecordingOptions.SectionName));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RecordingOptions>, RecordingOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IRecordingProcessLauncher, OsRecordingProcessLauncher>();
        services.TryAddSingleton<IRecordingGapSink, DbRecordingGapSink>();
        services.TryAddSingleton<ISegmentFrameCounter, FfprobeSegmentFrameCounter>();
        services.TryAddSingleton<ISegmentIndexWriter, DbSegmentIndexWriter>();
        services.AddSingleton<FfmpegRecorder>();
        services.AddSingleton<IRecordingDiagnostics>(sp => sp.GetRequiredService<FfmpegRecorder>());
        services.AddSingleton<IRecorder>(sp =>
        {
            var recorder = sp.GetRequiredService<FfmpegRecorder>();
            SeamCompatibility.EnsureSupported(recorder, IRecorder.CurrentVersion);
            return recorder;
        });

        // Enabled is read from configuration, not IOptions<RecordingOptions>: reading the options
        // validates them, and an empty OutputRoot is valid while recording is off.
        services.AddHostedService(sp => new RecordingHostedService(
            configuration.GetSection(RecordingOptions.SectionName).GetValue<bool>(nameof(RecordingOptions.Enabled)),
            sp.GetRequiredService<IRecorder>,
            sp.GetRequiredService<ICameraSource>(),
            sp.GetRequiredService<ILogger<RecordingHostedService>>(),
            sp.GetService<ICameraChangeNotifier>()));
        return services;
    }
}
