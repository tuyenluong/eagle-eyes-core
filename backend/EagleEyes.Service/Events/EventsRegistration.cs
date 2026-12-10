using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Events;

/// <summary>Wires the AI event consumer up. One call, so Program.cs stays a list of seams.</summary>
public static class EventsRegistration
{
    /// <summary>Registers the options, the adapter, the store and the hosted consumer.</summary>
    /// <param name="services">The container.</param>
    /// <param name="configuration">Where the section and the credentials come from.</param>
    /// <returns>The container, for chaining.</returns>
    public static IServiceCollection AddAiEventConsumer(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<EventBusOptions>(configuration.GetSection(EventBusOptions.SectionName));
        services.AddSingleton<EventCounters>();
        services.AddSingleton(sp =>
        {
            // Every connection goes through EagleEyesDb.Options: that is what sets busy_timeout,
            // WAL and foreign keys. Nothing here opens a DbConnection itself.
            var path = sp.GetRequiredService<IOptions<EventBusOptions>>().Value.DatabasePath;
            return EagleEyesDb.Options(path);
        });
        services.AddSingleton<EventStore>();
        // PROPOSAL: the webhook writes snapshots to the same store root the clip worker uses ("Clips:StoreRoot").
        // TryAdd, so the clip registration or a test may supply its own.
        services.TryAddSingleton<IObjectStore>(sp =>
            new Clips.FilesystemObjectStore(configuration[$"{Clips.ClipExtractionOptions.SectionName}:{nameof(Clips.ClipExtractionOptions.StoreRoot)}"] ?? "clips"));
        services.Configure<EventStreamOptions>(configuration.GetSection(EventStreamOptions.SectionName));
        services.AddSingleton(sp => new EventBroadcaster(sp.GetRequiredService<IOptions<EventStreamOptions>>().Value.SubscriberBuffer));
        services.AddSingleton<EventIngestor>();
        services.AddSingleton<WebhookRepublisher>();
        services.AddSingleton<IAiEventSource>(sp =>
        {
            var source = ActivatorUtilities.CreateInstance<MqttAiEventSource>(sp);
            SeamCompatibility.EnsureSupported(source, IAiEventSource.CurrentVersion);
            return source;
        });
        services.AddHostedService<EventConsumerService>();
        return services;
    }
}
