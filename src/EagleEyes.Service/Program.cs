using EagleEyes.Service;

var app = EagleEyesHost.Build(args);
app.Run();

// Exposed so tests can build the same host in-process.
namespace EagleEyes.Service
{
    using EagleEyes.Core;
    using EagleEyes.Service.Cameras;
    using EagleEyes.Service.MediaServer;
    using Microsoft.Extensions.Options;

    /// <summary>Builds the service host.</summary>
    public static class EagleEyesHost
    {
        /// <summary>Builds (does not start) the web application. <paramref name="configureServices"/> lets tests override registrations.</summary>
        public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices = null)
        {
            var builder = WebApplication.CreateBuilder(args);

            // No-op when run as a console (any OS); hooks into the Service Control Manager on Windows.
            builder.Host.UseWindowsService(options => options.ServiceName = "EagleEyes");

            builder.Services.AddGrpc();
            builder.Services.Configure<CameraOptions>(builder.Configuration.GetSection(CameraOptions.SectionName));
            // The one registration to change when cameras move to the database.
            builder.Services.AddSingleton<ICameraSource, ConfigurationCameraSource>();

            builder.Services.Configure<MediaServerOptions>(builder.Configuration.GetSection(MediaServerOptions.SectionName));
            builder.Services.AddHttpClient<MediaMtxClient>((sp, client) =>
            {
                var o = sp.GetRequiredService<IOptions<MediaServerOptions>>().Value;
                client.BaseAddress = new Uri(o.ApiBaseUrl);
                client.Timeout = o.RequestTimeout;
            });
            builder.Services.AddSingleton<IMediaServerControl>(sp =>
            {
                var control = sp.GetRequiredService<MediaMtxClient>();
                SeamCompatibility.EnsureSupported(control, IMediaServerControl.CurrentVersion);
                return control;
            });
            builder.Services.AddTransient<PathReconciler>();
            builder.Services.AddHostedService<MediaServerReconcileService>();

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
            app.MapGrpcService<CameraGrpcService>();
            return app;
        }
    }
}
