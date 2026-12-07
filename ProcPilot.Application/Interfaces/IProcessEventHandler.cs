using ProcPilot.Domain.Models;

namespace ProcPilot.Application.Interfaces;

/// <summary>
/// Receives the shared events in observation order, including empty batches for retry work.
/// Handlers are session singletons; scoped dependencies must be resolved in a private scope.
/// A cancelled batch may be retried, so handlers should tolerate repeated InstanceIds.
/// </summary>
public interface IProcessEventHandler
{
    Task HandleAsync(IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default);
}
