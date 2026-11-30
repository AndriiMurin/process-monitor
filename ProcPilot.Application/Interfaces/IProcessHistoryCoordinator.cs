namespace ProcPilot.Application.Interfaces;

public interface IProcessHistoryCoordinator
{
    string? LastError { get; }
    int PendingWriteCount { get; }
    Task PollAsync(CancellationToken cancellationToken = default);
}
