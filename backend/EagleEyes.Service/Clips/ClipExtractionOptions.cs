using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Clips;

/// <summary>Options bound from the "Clips" section: event clip and snapshot extraction.</summary>
public sealed class ClipExtractionOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Clips";

    /// <summary>Whether extraction runs at all. Off by default, like retention.</summary>
    public bool Enabled { get; set; }

    /// <summary>Seconds of footage before the event.</summary>
    public int PreSeconds { get; set; } = 5;

    /// <summary>Seconds of footage after the event.</summary>
    public int PostSeconds { get; set; } = 10;

    /// <summary>How many requests may wait; further requests are dropped.</summary>
    public int QueueCapacity { get; set; } = 100;

    /// <summary>Attempts in total, the first included, before a transient failure is given up on.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Seconds to wait between attempts.</summary>
    public int RetryDelaySeconds { get; set; } = 5;

    /// <summary>Folder of the filesystem object store.</summary>
    public string StoreRoot { get; set; } = "clips";
}

/// <summary>Refuses options that cannot work.</summary>
public sealed class ClipExtractionOptionsValidator : IValidateOptions<ClipExtractionOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ClipExtractionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        if (options.PreSeconds < 0) problems.Add($"{ClipExtractionOptions.SectionName}:PreSeconds is {options.PreSeconds}; it must not be negative.");
        if (options.PostSeconds < 0) problems.Add($"{ClipExtractionOptions.SectionName}:PostSeconds is {options.PostSeconds}; it must not be negative.");
        if (options.PreSeconds + options.PostSeconds < 1) problems.Add($"{ClipExtractionOptions.SectionName}: PreSeconds plus PostSeconds must be at least 1.");
        if (options.QueueCapacity < 1) problems.Add($"{ClipExtractionOptions.SectionName}:QueueCapacity is {options.QueueCapacity}; it must be at least 1.");
        if (options.MaxAttempts < 1) problems.Add($"{ClipExtractionOptions.SectionName}:MaxAttempts is {options.MaxAttempts}; it must be at least 1.");
        if (options.RetryDelaySeconds < 0) problems.Add($"{ClipExtractionOptions.SectionName}:RetryDelaySeconds is {options.RetryDelaySeconds}; it must not be negative.");
        if (string.IsNullOrWhiteSpace(options.StoreRoot)) problems.Add($"{ClipExtractionOptions.SectionName}:StoreRoot is empty.");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}

/// <summary>Wires clip extraction up.</summary>
public static class ClipExtractionRegistration
{
    /// <summary>Registers the queue, the worker and the options. Call after the data context options are registered.</summary>
    /// <param name="services">The container.</param>
    /// <param name="configuration">Where the "Clips" and "Recording" sections come from.</param>
    /// <returns>The container, for chaining.</returns>
    public static IServiceCollection AddClipExtraction(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(ClipExtractionOptions.SectionName);
        services.Configure<ClipExtractionOptions>(section);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClipExtractionOptions>, ClipExtractionOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SegmentLeases>();

        // Read from configuration, not IOptions: reading the options validates them, and they only matter when enabled.
        if (!section.GetValue<bool>(nameof(ClipExtractionOptions.Enabled))) return services;

        services.TryAddSingleton<Core.IObjectStore>(sp =>
            new FilesystemObjectStore(sp.GetRequiredService<IOptions<ClipExtractionOptions>>().Value.StoreRoot));
        services.TryAddSingleton<IClipEventStore, DbClipEventStore>();
        services.TryAddSingleton<IClipCameraDirectory, DbClipCameraDirectory>();
        services.TryAddSingleton<ClipArtefactResolver>();
        services.TryAddSingleton<IClipMaker>(sp => new FfmpegClipMaker(
            new FfmpegClipCutter(configuration["Recording:FfmpegPath"] ?? "ffmpeg"), sp.GetRequiredService<SegmentLeases>()));
        services.TryAddSingleton(sp => new ClipExtractionQueue(
            sp.GetRequiredService<IOptions<ClipExtractionOptions>>().Value.QueueCapacity,
            sp.GetRequiredService<ILogger<ClipExtractionQueue>>()));
        services.AddHostedService<ClipExtractionWorker>();
        return services;
    }
}
