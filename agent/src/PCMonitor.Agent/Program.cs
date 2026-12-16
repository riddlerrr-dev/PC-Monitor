using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;
using PCMonitor.Agent;

// Run only under the Service Control Manager, so it is never started by accident, for example on a development PC
// or by double-clicking it.
if (!WindowsServiceHelpers.IsWindowsService())
{
    await Console.Error.WriteLineAsync(
        "The PC Monitor agent only runs as a Windows service. See docs/testing.md for installing it on the test laptop.")
        .ConfigureAwait(false);
    return 1;
}

// An empty builder reads no appsettings.json, environment variables or command line: everything the agent is told
// comes from the hub or from an administrator's request in its locked data folder.
var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
{
    ApplicationName = AgentInfo.ServiceName,
    ContentRootPath = AppContext.BaseDirectory,
});

var fileLog = new FileLog(TimeProvider.System);
builder.Services.AddSingleton(fileLog);

builder.Services.AddWindowsService(options => options.ServiceName = AgentInfo.ServiceName);
// Replaces the default service lifetime, adding power events: a resume (Fast Startup or sleep) checks in at once.
builder.Services.AddSingleton<IHostLifetime, AgentServiceLifetime>();

// Important things go to the Windows event log; the local log in the data folder has more detail.
builder.Logging.SetMinimumLevel(LogLevel.Debug);
// A failed write to either is dropped, never thrown: a log that can't be written must not stop the agent. This
// replaces the plain event-log provider that AddWindowsService adds, which throws when the event log is unavailable.
builder.Logging.ClearProviders();
builder.Logging.AddProvider(new SafeEventLog(new EventLogSettings
{
    LogName = "Application",
    SourceName = AgentInfo.ServiceName, // registered by install-agent.ps1
}));
builder.Logging.AddFilter<SafeEventLog>(level => level >= LogLevel.Information);
builder.Logging.AddProvider(fileLog);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<WakeSignal>();
builder.Services.AddSingleton<IDataFolder>(new DataFolder(DataFolder.DefaultPath));
builder.Services.AddSingleton<IHubApi, HubClient>();
builder.Services.AddSingleton(_ => new Backoff(Random.Shared));
builder.Services.AddSingleton<INetworkEvents, WindowsNetworkEvents>();
builder.Services.AddHostedService<NetworkWatch>();
builder.Services.AddHostedService<AgentWorker>();

await builder.Build().RunAsync().ConfigureAwait(false);
return 0;
