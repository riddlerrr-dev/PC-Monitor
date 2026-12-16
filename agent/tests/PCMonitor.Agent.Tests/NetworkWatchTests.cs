using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace PCMonitor.Agent.Tests;

public sealed class NetworkWatchTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly WakeSignal _wake = new();
    private readonly CapturedLog _log = new();

    public void Dispose() => _wake.Dispose();

    [Fact]
    public async Task ANetworkChangeChecksInSoon()
    {
        var events = new FakeEvents(failures: 0);
        using var watch = new NetworkWatch(_wake, events, _log);

        await watch.StartAsync(CancellationToken.None);
        await watch.ExecuteTask!.WaitAsync(Limit);
        events.Change();

        Assert.Equal((NetworkWatch.Settle, "network change"), _wake.Take());
        Assert.Empty(_log.Entries);
        await watch.StopAsync(CancellationToken.None);
        Assert.Equal(1, events.Unsubscribes);
    }

    [Fact]
    public async Task NoNetworkAtStartDoesNotStopTheServiceAndItTriesAgain()
    {
        // Safe Mode without networking: subscribing throws "dead network". Starting must still succeed.
        var events = new FakeEvents(failures: 3);
        using var watch = new NetworkWatch(_wake, events, _log) { RetryEvery = TimeSpan.FromMilliseconds(5) };

        await watch.StartAsync(CancellationToken.None);
        await watch.ExecuteTask!.WaitAsync(Limit);

        Assert.Equal(4, events.Tries);
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("Can't listen for network changes", warning.Message, StringComparison.Ordinal);
        Assert.Contains(_log.Entries, e => e.Message == "Listening for network changes now");

        events.Change();
        Assert.NotNull(_wake.Take());
        await watch.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StoppingWhileWaitingToTryAgainEndsCleanly()
    {
        var events = new FakeEvents(failures: int.MaxValue);
        using var watch = new NetworkWatch(_wake, events, _log) { RetryEvery = TimeSpan.FromHours(1) };

        await watch.StartAsync(CancellationToken.None);
        await events.FirstTry.Task.WaitAsync(Limit);
        await watch.StopAsync(CancellationToken.None);

        await watch.ExecuteTask!.WaitAsync(Limit);
        Assert.True(watch.ExecuteTask.IsCompletedSuccessfully);
        Assert.Equal(1, events.Tries);
    }

    [Fact]
    public void WindowsEventsSubscribeAndUnsubscribe()
    {
        var events = new WindowsNetworkEvents();
        events.Subscribe(() => { });
        events.Unsubscribe();
        events.Unsubscribe(); // twice is harmless, as after a failed subscribe
    }

    private sealed class FakeEvents(int failures) : INetworkEvents
    {
        private Action? _onChange;

        public int Tries { get; private set; }

        public int Unsubscribes { get; private set; }

        public TaskCompletionSource FirstTry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Subscribe(Action onChange)
        {
            Tries++;
            FirstTry.TrySetResult();
            if (Tries <= failures)
            {
                throw new SocketException((int)SocketError.NetworkDown);
            }

            _onChange = onChange;
        }

        public void Unsubscribe()
        {
            Unsubscribes++;
            _onChange = null;
        }

        public void Change() => _onChange?.Invoke();
    }
}
