using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

public sealed class ProcessEventDetector : IProcessEventDetector
{
    private readonly IProcessMonitoringService _monitoring;
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private Dictionary<int, TrackedProcess>? _previous;
    public IReadOnlyDictionary<Guid, (int Pid, DateTime StartedAt)>? Baseline { get; private set; }

    public ProcessEventDetector(IProcessMonitoringService monitoring, TimeProvider? clock = null)
    {
        _monitoring = monitoring ?? throw new ArgumentNullException(nameof(monitoring));
        _clock = clock ?? TimeProvider.System;
    }

    public IReadOnlyList<ProcessEvent> Sample()
    {
        lock (_gate)
        {
            // A failed sample must not replace the last successful baseline.
            var snapshots = _monitoring.GetProcessList();
            var observedAt = _clock.GetUtcNow().UtcDateTime;
            var current = new Dictionary<int, TrackedProcess>();
            foreach (var snapshot in snapshots)
            {
                current[snapshot.Pid] = new TrackedProcess(Guid.NewGuid(), snapshot.Pid,
                    snapshot.Name, snapshot.StartedAt);
            }

            var events = new List<ProcessEvent>();
            if (_previous is not null)
            {
                foreach (var (pid, previous) in _previous)
                {
                    if (!current.TryGetValue(pid, out var next))
                    {
                        events.Add(CreateEvent(ProcessEventType.Exited, previous, observedAt));
                    }
                    else if (previous.StartedAt.HasValue && next.StartedAt.HasValue &&
                             previous.StartedAt != next.StartedAt)
                    {
                        events.Add(CreateEvent(ProcessEventType.Exited, previous, observedAt));
                        events.Add(CreateEvent(ProcessEventType.Started, next, observedAt));
                    }
                    else
                    {
                        // Preserve known identity if a later read cannot access it.
                        current[pid] = next with
                        {
                            InstanceId = previous.InstanceId,
                            StartedAt = next.StartedAt ?? previous.StartedAt,
                            Name = string.IsNullOrWhiteSpace(next.Name) ? previous.Name : next.Name
                        };
                    }
                }

                foreach (var (pid, next) in current)
                {
                    if (!_previous.ContainsKey(pid))
                        events.Add(CreateEvent(ProcessEventType.Started, next, observedAt));
                }
            }

            Baseline ??= current.Values.Where(p => p.StartedAt.HasValue)
                .ToDictionary(p => p.InstanceId, p => (p.Pid, p.StartedAt!.Value));
            _previous = current;
            return events;
        }
    }

    private static ProcessEvent CreateEvent(ProcessEventType type, TrackedProcess snapshot, DateTime observedAt) =>
        new(snapshot.InstanceId, type, snapshot.Pid, snapshot.Name, snapshot.StartedAt, observedAt);

    private sealed record TrackedProcess(Guid InstanceId, int Pid, string Name, DateTime? StartedAt);
}
