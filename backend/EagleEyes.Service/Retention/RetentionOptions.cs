using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Retention;

/// <summary>Options bound from the "Retention" section: when recorded segments are deleted.</summary>
public sealed class RetentionOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Retention";

    /// <summary>Whether retention runs at all. Off by default so no footage is deleted until an operator opts in.</summary>
    public bool Enabled { get; set; }

    /// <summary>Segments that ended more than this many whole hours ago are deleted. Default 168 (7 days).</summary>
    public int MaxAgeHours { get; set; } = 168;

    /// <summary>Deletion by volume starts when the volume holding the output root is fuller than this percent.</summary>
    public int HighWaterPercent { get; set; } = 90;

    /// <summary>Deletion by volume stops once the volume is at or below this percent.</summary>
    public int LowWaterPercent { get; set; } = 80;

    /// <summary>Seconds between retention passes.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Byte cap per Hybrid ring camera: after the age rule, its oldest segments are deleted until it holds at most this many bytes.
    /// Null or 0 means no cap. Proposal: the card fixes no figure, so the default is off until the owner picks one.
    /// </summary>
    public long? RingMaxBytesPerCamera { get; set; }

    /// <summary>The maximum age as a time span.</summary>
    public TimeSpan MaxAge => TimeSpan.FromHours(MaxAgeHours);
}

/// <summary>Refuses retention options that would delete everything at once or never settle.</summary>
public sealed class RetentionOptionsValidator : IValidateOptions<RetentionOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, RetentionOptions options)
    {
        var problems = Problems(options);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }

    /// <summary>Lists what is wrong with the options, in words an operator can act on.</summary>
    /// <param name="options">The options.</param>
    /// <returns>The problems; empty when the options are valid.</returns>
    public static IReadOnlyList<string> Problems(RetentionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();

        if (options.MaxAgeHours < 1)
        {
            problems.Add($"{RetentionOptions.SectionName}:MaxAgeHours is {options.MaxAgeHours}; it must be at least 1.");
        }

        if (options.HighWaterPercent > 99 || options.HighWaterPercent <= options.LowWaterPercent || options.LowWaterPercent <= 0)
        {
            problems.Add(
                $"{RetentionOptions.SectionName}: the water marks must satisfy 0 < LowWaterPercent < HighWaterPercent <= 99; got low {options.LowWaterPercent} and high {options.HighWaterPercent}.");
        }

        if (options.IntervalSeconds < 5)
        {
            problems.Add($"{RetentionOptions.SectionName}:IntervalSeconds is {options.IntervalSeconds}; it must be at least 5.");
        }

        if (options.RingMaxBytesPerCamera < 0)
        {
            problems.Add($"{RetentionOptions.SectionName}:RingMaxBytesPerCamera is {options.RingMaxBytesPerCamera}; it must be 0 (no cap), empty, or positive.");
        }

        return problems;
    }
}

/// <summary>Wires the retention options up.</summary>
public static class RetentionRegistration
{
    /// <summary>Binds the "Retention" section and registers its validator.</summary>
    /// <param name="services">The container.</param>
    /// <param name="configuration">Where the "Retention" section comes from.</param>
    /// <returns>The container, for chaining.</returns>
    public static IServiceCollection AddRetentionOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<RetentionOptions>(configuration.GetSection(RetentionOptions.SectionName));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RetentionOptions>, RetentionOptionsValidator>());
        return services;
    }

    /// <summary>Registers the retention pass and the hosted service that runs it. Call after the recorder and the data context options are registered.</summary>
    /// <param name="services">The container.</param>
    /// <param name="configuration">Where the "Retention" and "Recording" sections come from.</param>
    /// <returns>The container, for chaining.</returns>
    public static IServiceCollection AddRetention(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddRetentionOptions(configuration);
        services.Configure<RecordingOptionsRoot>(configuration.GetSection("Recording"));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IVolumeInfo, DriveVolumeInfo>();
        services.TryAddSingleton<IRetentionSegmentStore, DbRetentionSegmentStore>();
        services.TryAddSingleton<Clips.SegmentLeases>();
        services.TryAddSingleton<RetentionMetrics>();
        services.TryAddSingleton<RetentionPass>();

        // Read from configuration, not IOptions: reading the options validates them, and they only matter when enabled.
        var section = configuration.GetSection(RetentionOptions.SectionName);
        services.AddHostedService(sp => new RetentionHostedService(
            section.GetValue<bool>(nameof(RetentionOptions.Enabled)),
            section.GetValue<int?>(nameof(RetentionOptions.IntervalSeconds)) ?? new RetentionOptions().IntervalSeconds,
            sp.GetRequiredService<RetentionPass>,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<RetentionHostedService>>()));
        return services;
    }
}
