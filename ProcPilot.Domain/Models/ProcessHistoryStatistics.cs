namespace ProcPilot.Domain.Models;

public sealed record ProcessHistoryStatistics(
    string ProcessName,
    int LaunchCount,
    TimeSpan TotalCompletedDuration,
    DateTime? LastStartedAt);
