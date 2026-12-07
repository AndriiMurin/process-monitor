namespace ProcPilot.Application.Interfaces;

public interface IProcessHistoryCoordinator : IProcessEventHandler
{
    string? LastError { get; }
    int PendingWriteCount { get; }
    Task FlushAsync(CancellationToken cancellationToken = default);
}
