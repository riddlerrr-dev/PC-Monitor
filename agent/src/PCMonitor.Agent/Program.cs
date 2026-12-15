using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;
using PCMonitor.Agent;
using PCMonitor.Agent.Native;

// Run only under the Service Control Manager, so it is never started by accident, for example on a development PC
// or by double-clicking it.
if (!WindowsServiceHelpers.IsWindowsService())
{
    await Console.Error.WriteLineAsync(
        "The PC Monitor agent only runs as a Windows service. See docs/testing.md for installing it on the test laptop.")
        .ConfigureAwait(false);
    return 1;
}

// An empty builder reads no appsettings.json, environment variables or command line: the hello-world has no settings.
var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
{
    ApplicationName = AgentInfo.ServiceName,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Services.AddWindowsService(options => options.ServiceName = AgentInfo.ServiceName);
builder.Logging.AddEventLog(settings =>
{
    settings.LogName = "Application";
    settings.SourceName = AgentInfo.ServiceName; // registered by install-hello.ps1
});
builder.Logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Information);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ISessionApi, WtsSessionApi>();
builder.Services.AddSingleton<Func<TimeSpan>>(() => TimeSpan.FromMilliseconds(Environment.TickCount64));
builder.Services.AddHostedService<HelloWorker>();

await builder.Build().RunAsync().ConfigureAwait(false);
return 0;
