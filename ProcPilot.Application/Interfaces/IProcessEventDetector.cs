using ProcPilot.Domain.Models;

namespace ProcPilot.Application.Interfaces;

public interface IProcessEventDetector
{
    // Available after the first successful sample. No synthetic Started events.
    IReadOnlyDictionary<Guid, (int Pid, DateTime StartedAt)>? Baseline => null;

    // The first successful sample establishes a baseline and produces no events.
    IReadOnlyList<ProcessEvent> Sample();
}
