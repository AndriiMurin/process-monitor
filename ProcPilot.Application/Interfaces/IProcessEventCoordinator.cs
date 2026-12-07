namespace ProcPilot.Application.Interfaces;

public interface IProcessEventCoordinator
{
    string? LastError { get; }
    Task PollAsync(CancellationToken cancellationToken = default);
}
