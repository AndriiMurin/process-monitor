using System.ComponentModel;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

/// <summary>One coordinator owns the detector and retries pending writes for this application session.</summary>
public sealed class ProcessHistoryCoordinator(
    IProcessEventDetector detector, IServiceScopeFactory scopes) : IProcessHistoryCoordinator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, PendingExecution> _executions = new();
    private string? _lastError;
    private int _pendingWriteCount;
    public string? LastError => Volatile.Read(ref _lastError);
    public int PendingWriteCount => Volatile.Read(ref _pendingWriteCount);

    public async Task PollAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var errors = new List<string>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var processEvent in detector.Sample())
                {
                    if (processEvent.Type == ProcessEventType.Started)
                    {
                        _executions.TryAdd(processEvent.InstanceId, new PendingExecution(processEvent));
                    }
                    else if (_executions.TryGetValue(processEvent.InstanceId, out var execution))
                    {
                        execution.EndedAt ??= processEvent.OccurredAt;
                    }
                    // Exits of processes present in the initial baseline have no
                    // corresponding recorded start and must not create fabricated runs.
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
            {
                errors.Add($"Unable to sample processes: {ex.Message}");
            }

            foreach (var (instanceId, pending) in _executions.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pending.SavedId.HasValue && !pending.EndedAt.HasValue) continue;

                try
                {
                    // A fresh context per attempt prevents a failed EF write from
                    // contaminating later writes and avoids sharing DbContext across threads.
                    await using var scope = scopes.CreateAsyncScope();
                    var history = scope.ServiceProvider.GetRequiredService<IProcessExecutionHistoryService>();
                    if (!pending.SavedId.HasValue)
                    {
                        var start = pending.Start;
                        var saved = await history.AddExecutionAsync(new ProcessExecution
                        {
                            InstanceId = instanceId,
                            Pid = start.Pid,
                            ProcessName = string.IsNullOrWhiteSpace(start.ProcessName)
                                ? $"Unknown (PID {start.Pid})" : start.ProcessName,
                            StartedAt = start.StartedAt ?? start.OccurredAt,
                            IsStartTimeEstimated = !start.StartedAt.HasValue
                        }, cancellationToken).ConfigureAwait(false);
                        pending.SavedId = saved.Id;
                        if (saved.EndedAt.HasValue)
                        {
                            _executions.Remove(instanceId);
                            continue;
                        }
                    }

                    if (pending.EndedAt is DateTime endedAt)
                    {
                        if (!await history.UpdateEndedAtAsync(pending.SavedId.Value, endedAt, cancellationToken)
                            .ConfigureAwait(false))
                        {
                            pending.SavedId = null;
                            throw new InvalidOperationException("The history entry was removed; it will be recreated on retry.");
                        }
                        _executions.Remove(instanceId);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or DbException or DbUpdateException)
                {
                    errors.Add($"Unable to save process {pending.Start.Pid}: {ex.Message}");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _pendingWriteCount,
                _executions.Values.Count(e => !e.SavedId.HasValue || e.EndedAt.HasValue));
            Volatile.Write(ref _lastError, errors.Count == 0 ? null : string.Join(Environment.NewLine, errors));
            _gate.Release();
        }
    }

    private sealed class PendingExecution(ProcessEvent start)
    {
        public ProcessEvent Start { get; } = start;
        public int? SavedId { get; set; }
        public DateTime? EndedAt { get; set; }
    }
}
