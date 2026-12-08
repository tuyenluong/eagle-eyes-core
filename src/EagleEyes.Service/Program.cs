var builder = WebApplication.CreateBuilder(args);

// No-op when run as a console (any OS); hooks into the Service Control Manager on Windows.
builder.Host.UseWindowsService(options => options.ServiceName = "EagleEyes");

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Run();
