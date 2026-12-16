using Microsoft.Extensions.Logging;

namespace PCMonitor.Agent.Tests;

public class FileLogTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NothingIsWrittenBeforeTheFolderIsSafe()
    {
        using var folder = new TempFolder();
        using var log = new FileLog(new ManualTime(Start));
        log.CreateLogger("PCMonitor.Agent.AgentWorker").Write(LogLevel.Information, "early");
        Assert.Empty(Directory.GetFileSystemEntries(folder.Path));
    }

    [Fact]
    public void LinesHaveTimeLevelAndSource()
    {
        using var folder = new TempFolder();
        using var log = new FileLog(new ManualTime(Start));
        log.Start(folder.Path);
        log.CreateLogger("PCMonitor.Agent.AgentWorker").Write(LogLevel.Warning, "Hub unreachable");
        var text = File.ReadAllText(folder.File(FileLog.FileName));
        Assert.Equal("2026-12-15 17:00:00Z WARN  AgentWorker: Hub unreachable\r\n", text);
    }

    [Fact]
    public void TheLogRollsOverAndKeepsFiveFiles()
    {
        using var folder = new TempFolder();
        using var log = new FileLog(new ManualTime(Start), maxBytes: 200);
        log.Start(folder.Path);
        var logger = log.CreateLogger("Test");
        for (var i = 0; i < 100; i++)
        {
            logger.Write(LogLevel.Information, $"Line {i} with some padding to fill the file");
        }

        var files = Directory.GetFiles(folder.Path).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(["agent.1.log", "agent.2.log", "agent.3.log", "agent.4.log", "agent.log"], files);
        Assert.All(Directory.GetFiles(folder.Path), f => Assert.True(new FileInfo(f).Length <= 200));
        Assert.Contains("Line 99", File.ReadAllText(folder.File("agent.log")), StringComparison.Ordinal);
    }
}
