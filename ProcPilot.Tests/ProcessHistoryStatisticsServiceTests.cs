using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ProcessHistoryStatisticsServiceTests
{
    [Fact]
    public async Task Statistics_CountAllStartsButOnlySumValidCompletedDurations()
    {
        var start = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
        var history = new MemoryHistoryService();
        history.Entries.AddRange([
            new() { ProcessName = "editor", StartedAt = start, EndedAt = start.AddDays(2) },
            new() { ProcessName = "EDITOR", StartedAt = start.AddDays(3), EndedAt = start.AddDays(3).AddMinutes(5) },
            new() { ProcessName = "editor", StartedAt = start.AddDays(4) },
            new() { ProcessName = "editor", StartedAt = start, EndedAt = start.AddMinutes(-1) },
            new() { ProcessName = "other", StartedAt = start, EndedAt = start.AddHours(10) }
        ]);
        var statistics = await new ProcessHistoryStatisticsService(history).GetStatisticsAsync(" editor ");
        Assert.Equal(4, statistics.LaunchCount);
        Assert.Equal(TimeSpan.FromDays(2) + TimeSpan.FromMinutes(5), statistics.TotalCompletedDuration);
        Assert.Equal(start.AddDays(4), statistics.LastStartedAt);
    }

    [Fact]
    public async Task Statistics_NoHistoryReturnsZerosAndNoLastStart()
    {
        var result = await new ProcessHistoryStatisticsService(new MemoryHistoryService()).GetStatisticsAsync("missing");
        Assert.Equal(0, result.LaunchCount);
        Assert.Equal(TimeSpan.Zero, result.TotalCompletedDuration);
        Assert.Null(result.LastStartedAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Statistics_RejectsEmptyNames(string name)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new ProcessHistoryStatisticsService(new MemoryHistoryService()).GetStatisticsAsync(name));
    }
}
