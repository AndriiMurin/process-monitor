using ProcPilot.Domain.Models;

namespace ProcPilot.Application.Interfaces;

public interface IProcessBlockingCoordinator : IProcessEventHandler
{
    bool IsEnabled { get; }

    string? LastError { get; }

    IReadOnlyList<ProcessBlockingResult> RecentResults { get; }

    event EventHandler<ProcessBlockingResult>? ProcessBlocked;

    void SetEnabled(bool isEnabled);
}
