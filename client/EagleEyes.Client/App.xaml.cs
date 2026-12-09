using System.Windows;
using EagleEyes.Client.Services;
using EagleEyes.Client.ViewModels;
using EagleEyes.Contracts.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EagleEyes.Client;

public partial class App : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Last-resort handlers: log, never crash silently on a stray exception.
        DispatcherUnhandledException += (_, args) =>
        {
            _host?.Services.GetService<ILogger<App>>()?.LogError(args.Exception, "Unhandled UI exception");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _host?.Services.GetService<ILogger<App>>()?.LogError(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        try
        {
            var builder = Host.CreateApplicationBuilder(e.Args); // appsettings.json + env vars + logging
            builder.Services.Configure<ClientSettings>(builder.Configuration.GetSection(ClientSettings.SectionName));

            // The generated client is registered here and consumed only by CameraCatalog.
            builder.Services.AddGrpcClient<CameraService.CameraServiceClient>((sp, o) =>
                o.Address = new Uri(sp.GetRequiredService<IOptions<ClientSettings>>().Value.BackendAddress));
            builder.Services.AddGrpcClient<VmsService.VmsServiceClient>((sp, o) =>
                o.Address = new Uri(sp.GetRequiredService<IOptions<ClientSettings>>().Value.BackendAddress));
            builder.Services.AddSingleton<IAlarmFeed, GrpcAlarmFeed>();
            // No playback RPC exists in the contracts yet: the stub reports no segments.
            builder.Services.AddSingleton<IPlaybackClipSource, NullPlaybackClipSource>();
            builder.Services.AddSingleton<ICameraCatalog, CameraCatalog>();
            builder.Services.AddSingleton<ConnectionMonitor>();
            builder.Services.AddSingleton<IConnectionMonitor>(sp => sp.GetRequiredService<ConnectionMonitor>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<ConnectionMonitor>());

            builder.Services.AddSingleton<ConnectionStatusViewModel>();
            builder.Services.AddSingleton<CameraListViewModel>();
            builder.Services.AddSingleton<EagleEyes.Client.Core.Wall.ITileDecoderFactory, NullTileDecoderFactory>();
            builder.Services.AddSingleton<CameraWallViewModel>();
            builder.Services.AddSingleton<PlaybackViewModel>();
            builder.Services.AddSingleton<ShellViewModel>();
            builder.Services.AddTransient<SecondWindowViewModel>();
            builder.Services.AddSingleton<MainWindow>();
            builder.Services.AddTransient<SecondWindow>();
            builder.Services.AddSingleton<Func<SecondWindow>>(sp => () => sp.GetRequiredService<SecondWindow>());

            _host = builder.Build();

            // Show the window first; the monitor connects in the background, so an unreachable backend
            // shows "Disconnected" instead of blocking startup.
            _host.Services.GetRequiredService<MainWindow>().Show();
            await _host.StartAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Eagle Eyes failed to start:\n{ex.Message}", "Eagle Eyes", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            try { await _host.StopAsync(TimeSpan.FromSeconds(3)); } catch { /* shutting down */ }
            _host.Dispose();
        }
        base.OnExit(e);
    }
}
