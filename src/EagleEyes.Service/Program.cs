using EagleEyes.Service;

var app = EagleEyesHost.Build(args);
app.Run();

// Exposed so tests can build the same host in-process.
namespace EagleEyes.Service
{
    using EagleEyes.Service.Cameras;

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

            configureServices?.Invoke(builder.Services);

            var app = builder.Build();
            app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
            app.MapGrpcService<CameraGrpcService>();
            return app;
        }
    }
}
