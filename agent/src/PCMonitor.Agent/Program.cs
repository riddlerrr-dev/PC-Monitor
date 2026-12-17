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

var fileLog = new FileLog(new AgentTime());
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

// The PC's clock, and a counter that setting the clock doesn't change (docs/decisions/0004-agent-enforcement.md).
builder.Services.AddSingleton<TimeProvider, AgentTime>();
builder.Services.AddSingleton(services =>
    new WakeSignal(TimeProvider.System, new KernelPowerLog(), services.GetRequiredService<ILogger<WakeSignal>>()));
builder.Services.AddSingleton<IDataFolder>(new DataFolder(DataFolder.DefaultPath));
builder.Services.AddSingleton<IHubApi, HubClient>();
builder.Services.AddSingleton(_ => new Backoff(Random.Shared));
builder.Services.AddSingleton<INetworkEvents, WindowsNetworkEvents>();
builder.Services.AddHostedService<NetworkWatch>();
builder.Services.AddHostedService<ScreenWatch>(); // Modern Standby: waking shows as the screen coming on
builder.Services.AddSingleton(services =>
{
    var logger = services.GetRequiredService<ILogger<LoopWatchdog>>();
    return new LoopWatchdog(LoopWatchdog.AwakeTime, message => LoopWatchdog.EndService(logger, message));
});
builder.Services.AddSingleton(services => new AgentParts(
    new WindowsPower(),
    new ScreenMessenger(
        new PCMonitor.Agent.Native.WtsSessionApi(),
        services.GetRequiredService<ILogger<ScreenMessenger>>(),
        () => services.GetRequiredService<WakeSignal>().ScreenOff),
    new WindowsNetworkStatus(),
    services.GetRequiredService<LoopWatchdog>()));
builder.Services.AddHostedService(services => new AgentWorker(
    services.GetRequiredService<ILogger<AgentWorker>>(),
    services.GetRequiredService<IDataFolder>(),
    services.GetRequiredService<IHubApi>(),
    services.GetRequiredService<FileLog>(),
    services.GetRequiredService<WakeSignal>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<Backoff>(),
    services.GetRequiredService<AgentParts>()));

await builder.Build().RunAsync().ConfigureAwait(false);
return 0;
