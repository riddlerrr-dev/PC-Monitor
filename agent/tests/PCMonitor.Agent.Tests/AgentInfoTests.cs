using System.Text.RegularExpressions;

namespace PCMonitor.Agent.Tests;

public partial class AgentInfoTests
{
    [Theory]
    [InlineData("0.1.0+0123456789abcdef0123456789abcdef01234567", "0.1.0+0123456")]
    [InlineData("0.1.0", "0.1.0")]
    [InlineData("1.2.3-beta.4+abc", "1.2.3-beta.4+abc")]
    [InlineData("0.1.0+", "0.1.0")]
    [InlineData(null, "0.0.0")]
    [InlineData("", "0.0.0")]
    [InlineData("1.0 beta", "0.0.0")]
    [InlineData("1.0.0-a-very-long-pre-release-label-indeed", "0.0.0")]
    public void VersionFitsWhatTheHubAccepts(string? informational, string expected) =>
        Assert.Equal(expected, AgentInfo.FormatVersion(informational));

    [Fact]
    public void TheBuildsOwnVersionIsAccepted() => Assert.Matches(HubVersionPattern(), AgentInfo.Version);

    // The hub's rule (app/agent_api.py, CheckinIn).
    [GeneratedRegex(@"^[0-9A-Za-z.+-]{1,32}$")]
    private static partial Regex HubVersionPattern();
}
