namespace ProcPilot.Domain.Models;

public enum ProcessEventType
{
    Started,
    Exited
}

public sealed record ProcessEvent(
    Guid InstanceId,
    ProcessEventType Type,
    int Pid,
    string ProcessName,
    DateTime? StartedAt,
    DateTime OccurredAt);
