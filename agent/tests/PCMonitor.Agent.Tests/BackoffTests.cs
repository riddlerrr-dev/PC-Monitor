namespace PCMonitor.Agent.Tests;

public class BackoffTests
{
    [Fact]
    public void AboutEveryThirtySecondsWhileItWorks()
    {
        var backoff = new Backoff(new FixedRandom(0.5));
        Assert.Equal(TimeSpan.FromSeconds(30), backoff.AfterSuccess());
    }

    [Fact]
    public void WaitsGrowWhenTheHubCantBeReachedUpToACap()
    {
        var backoff = new Backoff(new FixedRandom(0.5));
        var waits = Enumerable.Range(0, 8).Select(_ => backoff.AfterFailure().TotalSeconds).ToList();
        Assert.Equal([15, 30, 60, 120, 240, 240, 240, 240], waits);
        Assert.Equal(8, backoff.Failures);
    }

    [Fact]
    public void BackToThirtySecondsAsSoonAsACheckInWorks()
    {
        var backoff = new Backoff(new FixedRandom(0.5));
        backoff.AfterFailure();
        backoff.AfterFailure();
        backoff.AfterFailure();
        Assert.Equal(TimeSpan.FromSeconds(30), backoff.AfterSuccess());
        Assert.Equal(TimeSpan.FromSeconds(15), backoff.AfterFailure());
    }

    [Fact]
    public void ResetStartsTheGrowingWaitAgain()
    {
        var backoff = new Backoff(new FixedRandom(0.5));
        for (var i = 0; i < 6; i++)
        {
            backoff.AfterFailure();
        }

        backoff.Reset(); // the network came back
        Assert.Equal(TimeSpan.FromSeconds(15), backoff.AfterFailure());
    }

    [Fact]
    public void SlowlyWhenTheHubRefusesTheToken()
    {
        var backoff = new Backoff(new FixedRandom(0.5));
        Assert.Equal(TimeSpan.FromMinutes(5), backoff.AfterRefused());
        Assert.Equal(TimeSpan.FromMinutes(5), backoff.AfterRefused());
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.999999)]
    public void RandomnessStaysWithinItsRange(double random)
    {
        var backoff = new Backoff(new FixedRandom(random));
        var success = backoff.AfterSuccess().TotalSeconds;
        Assert.InRange(success, 27, 33);
        var retry = backoff.AfterFailure().TotalSeconds;
        Assert.InRange(retry, 12, 18);
        for (var i = 0; i < 10; i++)
        {
            retry = backoff.AfterFailure().TotalSeconds;
        }

        Assert.InRange(retry, 192, 288); // at most a few minutes
        Assert.InRange(backoff.AfterRefused().TotalSeconds, 240, 360);
    }

    [Fact]
    public void RealRandomnessGivesDifferentWaits()
    {
        var backoff = new Backoff(new Random(1));
        var waits = Enumerable.Range(0, 5).Select(_ => backoff.AfterSuccess()).Distinct().Count();
        Assert.True(waits > 1);
    }
}
