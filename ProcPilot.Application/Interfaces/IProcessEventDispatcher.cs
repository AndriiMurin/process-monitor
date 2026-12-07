using ProcPilot.Domain.Models;

namespace ProcPilot.Application.Interfaces;

public interface IProcessEventDispatcher
{
    Task<IReadOnlyList<string>> DispatchAsync(
        IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default);
}
