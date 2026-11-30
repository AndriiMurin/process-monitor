using ProcPilot.Domain.Models;

namespace ProcPilot.Application.Interfaces;

public interface IProcessHistoryStatisticsService
{
    Task<ProcessHistoryStatistics> GetStatisticsAsync(string processName, CancellationToken cancellationToken = default);
}
