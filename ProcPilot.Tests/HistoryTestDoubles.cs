using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Tests;

internal sealed class ScriptedEventDetector : IProcessEventDetector
{
    public IReadOnlyDictionary<Guid, (int Pid, DateTime StartedAt)>? Baseline { get; set; }
    public IReadOnlyList<ProcessEvent> Events { get; set; } = [];
    public bool Fail { get; set; }
    public IReadOnlyList<ProcessEvent> Sample()
    {
        if (Fail) throw new InvalidOperationException("Test sample unavailable");
        var events = Events;
        Events = [];
        return events;
    }
}

internal sealed class MemoryHistoryService : IProcessExecutionHistoryService
{
    public List<ProcessExecution> Entries { get; } = [];
    public int AddFailures { get; set; }
    public int CompletionFailures { get; set; }
    public bool LoseNextInsertResponse { get; set; }
    public bool CancelNextInsert { get; set; }
    public int AddCalls { get; private set; }
    public int ReadFailures { get; set; }

    public Task<IReadOnlyList<ProcessExecution>> GetOpenExecutionsAsync(CancellationToken cancellationToken = default)
    {
        if (ReadFailures > 0)
        {
            ReadFailures--;
            throw new InvalidOperationException("Test read failed");
        }
        return Task.FromResult<IReadOnlyList<ProcessExecution>>(Entries
            .Where(e => e.EndedAt is null && !e.IsStartTimeEstimated && e.InstanceId.HasValue).ToArray());
    }

    public Task<ProcessExecution> AddExecutionAsync(ProcessExecution execution, CancellationToken cancellationToken = default)
    {
        AddCalls++;
        if (AddFailures > 0)
        {
            AddFailures--;
            throw new InvalidOperationException("Test database unavailable");
        }
        if (CancelNextInsert)
        {
            CancelNextInsert = false;
            throw new OperationCanceledException(cancellationToken);
        }
        var existing = execution.InstanceId.HasValue
            ? Entries.FirstOrDefault(e => e.InstanceId == execution.InstanceId) : null;
        if (existing is not null) return Task.FromResult(existing);
        execution.Id = Entries.Count + 1;
        Entries.Add(execution);
        if (LoseNextInsertResponse)
        {
            LoseNextInsertResponse = false;
            throw new InvalidOperationException("Insert committed, response lost");
        }
        return Task.FromResult(execution);
    }

    public Task<bool> UpdateEndedAtAsync(int id, DateTime endedAt, CancellationToken cancellationToken = default)
    {
        if (CompletionFailures > 0)
        {
            CompletionFailures--;
            throw new InvalidOperationException("Test update failed");
        }
        var execution = Entries.FirstOrDefault(e => e.Id == id);
        if (execution is null) return Task.FromResult(false);
        execution.EndedAt ??= endedAt < execution.StartedAt ? execution.StartedAt : endedAt;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<ProcessExecution>> GetAllAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProcessExecution>>(Entries.ToArray());

    public Task<IReadOnlyList<ProcessExecution>> GetByProcessNameAsync(string processName, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProcessExecution>>(Entries
            .Where(e => string.Equals(e.ProcessName, processName, StringComparison.OrdinalIgnoreCase)).ToArray());
}
