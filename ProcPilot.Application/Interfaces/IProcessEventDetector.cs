using ProcPilot.Domain.Models;

namespace ProcPilot.Application.Interfaces;

public interface IProcessEventDetector
{
    // The first successful sample establishes a baseline and produces no events.
    IReadOnlyList<ProcessEvent> Sample();
}
