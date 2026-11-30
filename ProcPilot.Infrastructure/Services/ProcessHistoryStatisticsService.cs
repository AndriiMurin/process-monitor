using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

public sealed class ProcessHistoryStatisticsService(IProcessExecutionHistoryService history)
    : IProcessHistoryStatisticsService
{
    public async Task<ProcessHistoryStatistics> GetStatisticsAsync(
        string processName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        var name = processName.Trim();
        var executions = await history.GetByProcessNameAsync(name, cancellationToken);
        // Open and malformed historical rows do not contribute a completed duration.
        var ticks = executions.Where(e => e.EndedAt.HasValue && e.EndedAt >= e.StartedAt)
            .Sum(e => (e.EndedAt!.Value - e.StartedAt).Ticks);
        return new ProcessHistoryStatistics(name, executions.Count, TimeSpan.FromTicks(ticks),
            executions.Count == 0 ? null : executions.Max(e => e.StartedAt));
    }
}
