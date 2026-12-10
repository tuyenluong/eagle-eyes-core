using EagleEyes.Service;

var app = EagleEyesHost.Build(args, useSerilog: true);
app.Run();

// Exposed so tests can build the same host in-process.
namespace EagleEyes.Service
{
    using EagleEyes.Core;
    using EagleEyes.Service.Cameras;
    using EagleEyes.Service.Events;
    using EagleEyes.Service.Health;
    using EagleEyes.Service.Clips;
    using EagleEyes.Service.MediaServer;
    using EagleEyes.Service.Playback;
    using EagleEyes.Service.Recording;
    using EagleEyes.Service.Retention;
    using Microsoft.Extensions.Options;
    using Serilog;

    /// <summary>Builds the service host.</summary>
    public static class EagleEyesHost
    {
        /// <summary>Builds (does not start) the web application. <paramref name="configureServices"/> lets tests override registrations.</summary>
        /// <param name="args">Command-line arguments.</param>
        /// <param name="configureServices">Overrides registrations.</param>
        /// <param name="useSerilog">
        /// Replaces the default logging with Serilog configured from the "Serilog" section (console and a rolling file).
        /// Only Program.cs sets it, so a host built in-process by a test never opens a log file.
        /// </param>
        public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices = null, bool useSerilog = false)
        {
            // A Windows service starts in System32. Anchor the content root, appsettings.json and every
            // relative path (logs/, vms.db) to the install folder instead. Console runs are unchanged.
            var asService = Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();
            if (asService) Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = asService ? AppContext.BaseDirectory : null,
            });

            if (useSerilog)
            {
                builder.Host.UseSerilog((context, services, logger) => logger
                    .ReadFrom.Configuration(context.Configuration)
                    .ReadFrom.Services(services));
            }

            // No-op when run as a console (any OS); hooks into the Service Control Manager on Windows.
            builder.Host.UseWindowsService(options => options.ServiceName = "EagleEyes");

            builder.Services.AddGrpc();
            builder.Services.Configure<CameraOptions>(builder.Configuration.GetSection(CameraOptions.SectionName));
            // Cameras:Source selects the camera list. Configuration (default) keeps existing configs working
            // unchanged; Database serves and edits the cameras table (needs the EventBus:DatabasePath database).
            if (string.Equals(builder.Configuration[$"{CameraOptions.SectionName}:{nameof(CameraOptions.Source)}"],
                    CameraOptions.DatabaseSource, StringComparison.OrdinalIgnoreCase))
            {
                builder.Services.AddSingleton<DatabaseCameraSource>();
                builder.Services.AddSingleton<ICameraSource>(sp => sp.GetRequiredService<DatabaseCameraSource>());
                builder.Services.AddSingleton<ICameraStore>(sp => sp.GetRequiredService<DatabaseCameraSource>());
                // The recorder and the MediaMTX path control follow adds and removes through this signal.
                builder.Services.AddSingleton<ICameraChangeNotifier>(sp => sp.GetRequiredService<DatabaseCameraSource>());
            }
            else
            {
                builder.Services.AddSingleton<ICameraSource, ConfigurationCameraSource>();
            }

            builder.Services.Configure<MediaServerOptions>(builder.Configuration.GetSection(MediaServerOptions.SectionName));
            builder.Services.AddHttpClient<MediaMtxClient>((sp, client) =>
            {
                var o = sp.GetRequiredService<IOptions<MediaServerOptions>>().Value;
                client.BaseAddress = new Uri(o.ApiBaseUrl);
                client.Timeout = o.RequestTimeout;
            });
            // NVR playback: optional INvrAdapter (none registered today) and its window cache.
            builder.Services.AddSingleton<NvrPlayback>();
            builder.Services.AddSingleton<IMediaServerControl>(sp =>
            {
                var control = sp.GetRequiredService<MediaMtxClient>();
                SeamCompatibility.EnsureSupported(control, IMediaServerControl.CurrentVersion);
                return control;
            });
            builder.Services.AddTransient<PathReconciler>();
            builder.Services.AddHostedService<MediaServerReconcileService>();

            // Seam S9/S10: the AI event bus consumer and the adapter behind it.
            builder.Services.AddAiEventConsumer(builder.Configuration);

            // Seam S4: the recorder. With Recording:Enabled, the enabled cameras record from host start to host stop.
            builder.Services.AddRecorder(builder.Configuration);

            // Retention: deletes old segments and rows. Off unless Retention:Enabled.
            builder.Services.AddRetention(builder.Configuration);

            // Event clips and snapshots: cut from recorded segments into the object store. Off unless Clips:Enabled.
            builder.Services.AddClipExtraction(builder.Configuration);

            configureServices?.Invoke(builder.Services);

            var app = builder.Build();
            app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
            app.MapGet("/health/media", async (MediaMtxClient media, CancellationToken ct) =>
            {
                var h = await media.GetHealthAsync(ct);
                var body = new
                {
                    reachable = h.Reachable,
                    error = h.Error,
                    paths = h.Paths.Select(p => new { name = p.Name, ready = p.Ready }),
                };
                return h.Reachable ? Results.Ok(body) : Results.Json(body, statusCode: 503);
            });
            app.MapGet("/health/recording", async (IServiceProvider sp, IConfiguration config, ICameraSource cameras, CancellationToken ct) =>
            {
                var enabled = config.GetSection(RecordingOptions.SectionName).GetValue<bool>(nameof(RecordingOptions.Enabled));
                var report = await new RecordingHealth(enabled, sp.GetRequiredService<IRecordingDiagnostics>, cameras).CheckAsync(ct);
                return Results.Json(report, statusCode: report.StatusCode);
            });
            // Rejected and dropped events where a human can read them. "An integration that fails
            // quietly is the failure mode we said we would not accept."
            app.MapGet("/health/events", (EventCounters counters, IOptions<EventBusOptions> bus) => Results.Ok(new
            {
                enabled = bus.Value.Enabled,
                broker = $"{bus.Value.Host}:{bus.Value.Port}",
                tls = bus.Value.UseTls,
                topicFilter = bus.Value.TopicFilter,
                qos = bus.Value.QualityOfService,
                counters = counters.Snapshot(),
            }));
            app.MapPlayback();
            app.MapWebhookEvents(app.Configuration);
            app.MapGrpcService<CameraGrpcService>();
            app.MapGrpcService<VmsGrpcService>();
            return app;
        }
    }
}
