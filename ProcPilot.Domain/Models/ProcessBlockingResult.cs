namespace ProcPilot.Domain.Models;

public enum ProcessBlockingOutcome
{
    Terminated,
    RejectedProtected,
    AlreadyExited,
    NotFound,
    AccessDenied,
    Failed
}

public sealed record ProcessBlockingResult(
    Guid InstanceId,
    int Pid,
    string ProcessName,
    ProcessBlockingOutcome Outcome,
    bool IsSuccess,
    string Message,
    DateTime OccurredAt);
