using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

/// <summary>Receives shared events and retries pending history writes for this application session.</summary>
public sealed class ProcessHistoryCoordinator(
    IServiceScopeFactory scopes, IProcessEventDetector? detector = null) : IProcessHistoryCoordinator
{
    private bool _restored;
    private readonly Dictionary<Guid, DateTime> _baselineExits = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, PendingExecution> _executions = new();
    private string? _lastError;
    private int _pendingWriteCount;
    public string? LastError => Volatile.Read(ref _lastError);
    public int PendingWriteCount => Volatile.Read(ref _pendingWriteCount);

    public Task FlushAsync(CancellationToken cancellationToken = default) => HandleAsync([], cancellationToken);

    public async Task HandleAsync(IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var errors = new List<string>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var processEvent in events)
            {
                if (processEvent.Type == ProcessEventType.Started)
                {
                    _executions.TryAdd(processEvent.InstanceId, new PendingExecution(processEvent.Pid, processEvent));
                }
                else if (_executions.TryGetValue(processEvent.InstanceId, out var execution))
                {
                    execution.EndedAt ??= processEvent.OccurredAt;
                }
                else if (!_restored && detector?.Baseline?.ContainsKey(processEvent.InstanceId) == true)
                {
                    _baselineExits.TryAdd(processEvent.InstanceId, processEvent.OccurredAt);
                }
            }

            if (!_restored && detector?.Baseline is { } baseline)
            {
                try
                {
                    if (baseline.Count > 0)
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var history = scope.ServiceProvider.GetRequiredService<IProcessExecutionHistoryService>();
                        var rows = await history.GetOpenExecutionsAsync(cancellationToken).ConfigureAwait(false);
                        var matches = rows.ToLookup(e => (e.Pid, e.StartedAt));
                        foreach (var (id, identity) in baseline)
                        {
                            var candidates = matches[identity];
                            if (candidates.Count() != 1) continue;
                            _executions.TryAdd(id, new PendingExecution(identity.Pid, null)
                            {
                                SavedId = candidates.Single().Id,
                                EndedAt = _baselineExits.TryGetValue(id, out var end) ? end : null
                            });
                        }
                    }
                    _baselineExits.Clear();
                    _restored = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or DbException or DbUpdateException)
                {
                    errors.Add($"Unable to restore process history: {ex.Message}");
                }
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
                        var start = pending.Start ?? throw new InvalidOperationException("Missing process start.");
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
                            if (pending.Start is null)
                            {
                                // A removed baseline row must never be recreated as a launch.
                                _executions.Remove(instanceId);
                                continue;
                            }
                            pending.SavedId = null;
                            throw new InvalidOperationException("The history entry was removed; it will be recreated on retry.");
                        }
                        _executions.Remove(instanceId);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or DbException or DbUpdateException)
                {
                    errors.Add($"Unable to save process {pending.Pid}: {ex.Message}");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _pendingWriteCount,
                _baselineExits.Count + _executions.Values.Count(e => !e.SavedId.HasValue || e.EndedAt.HasValue));
            Volatile.Write(ref _lastError, errors.Count == 0 ? null : string.Join(Environment.NewLine, errors));
            _gate.Release();
        }
    }

    private sealed class PendingExecution(int pid, ProcessEvent? start)
    {
        public int Pid { get; } = pid;
        public ProcessEvent? Start { get; } = start;
        public int? SavedId { get; set; }
        public DateTime? EndedAt { get; set; }
    }
}
