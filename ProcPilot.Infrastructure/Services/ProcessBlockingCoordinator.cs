using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

/// <summary>Automatically terminates newly started processes matching active blocklist rules.</summary>
public sealed class ProcessBlockingCoordinator : IProcessBlockingCoordinator
{
    private const int MaxRecentResults = 100;
    private readonly IServiceScopeFactory _scopes;
    private readonly IProcessControlService _processControl;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _resultsLock = new();
    private readonly HashSet<Guid> _handledInstances = new();
    private readonly Queue<ProcessBlockingResult> _recentResults = new();
    private bool _isEnabled = true;
    private string? _lastError;

    public ProcessBlockingCoordinator(
        IServiceScopeFactory scopes,
        IProcessControlService processControl)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _processControl = processControl ?? throw new ArgumentNullException(nameof(processControl));
    }

    public bool IsEnabled => Volatile.Read(ref _isEnabled);

    public string? LastError => Volatile.Read(ref _lastError);

    public IReadOnlyList<ProcessBlockingResult> RecentResults
    {
        get
        {
            lock (_resultsLock)
            {
                return _recentResults.ToArray();
            }
        }
    }

    public event EventHandler<ProcessBlockingResult>? ProcessBlocked;

    public void SetEnabled(bool isEnabled) => Volatile.Write(ref _isEnabled, isEnabled);

    public async Task HandleAsync(IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0)
        {
            return;
        }

        List<ProcessBlockingResult>? notifications = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var exitedInBatch = new HashSet<Guid>();
            var candidateStarts = new List<ProcessEvent>();
            foreach (var processEvent in events)
            {
                if (processEvent.Type == ProcessEventType.Exited)
                {
                    exitedInBatch.Add(processEvent.InstanceId);
                    _handledInstances.Remove(processEvent.InstanceId);
                }
                else if (processEvent.Type == ProcessEventType.Started &&
                         !_handledInstances.Contains(processEvent.InstanceId))
                {
                    candidateStarts.Add(processEvent);
                }
            }

            if (!IsEnabled || candidateStarts.Count == 0)
            {
                return;
            }

            IReadOnlyList<BlockedProcess> rules;
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var blockedService = scope.ServiceProvider.GetRequiredService<IBlockedProcessService>();
                rules = await blockedService.GetAllAsync(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _lastError, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, $"Unable to load blocked processes: {ex.Message}");
                throw;
            }

            var activeBlockedNames = rules
                .Where(rule => rule.IsEnabled)
                .Select(rule => ProcessControlService.NormalizeProcessName(rule.ProcessName))
                .Where(name => name.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            notifications = new List<ProcessBlockingResult>();
            foreach (var started in candidateStarts)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var alreadyExited = exitedInBatch.Contains(started.InstanceId);
                if (!alreadyExited)
                {
                    _handledInstances.Add(started.InstanceId);
                }

                var normalizedName = ProcessControlService.NormalizeProcessName(started.ProcessName);
                if (normalizedName.Length == 0 || !activeBlockedNames.Contains(normalizedName))
                {
                    continue;
                }

                var result = alreadyExited
                    ? new ProcessBlockingResult(
                        started.InstanceId,
                        started.Pid,
                        started.ProcessName,
                        ProcessBlockingOutcome.AlreadyExited,
                        false,
                        $"Process '{started.ProcessName}' (PID {started.Pid}) exited before blocking ran.",
                        DateTime.UtcNow)
                    : TerminateSafely(started);

                RecordResult(result);
                notifications.Add(result);
            }
        }
        finally
        {
            _gate.Release();
        }

        if (notifications is null)
        {
            return;
        }

        foreach (var result in notifications)
        {
            ProcessBlocked?.Invoke(this, result);
        }
    }

    private void RecordResult(ProcessBlockingResult result)
    {
        lock (_resultsLock)
        {
            _recentResults.Enqueue(result);
            while (_recentResults.Count > MaxRecentResults)
            {
                _recentResults.Dequeue();
            }
        }
    }

    private ProcessBlockingResult TerminateSafely(ProcessEvent started)
    {
        try
        {
            return MapResult(started, _processControl.TerminateProcess(
                started.Pid, started.ProcessName, started.StartedAt));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Volatile.Write(ref _lastError, $"Failed to terminate '{started.ProcessName}' (PID {started.Pid}): {ex.Message}");
            return new ProcessBlockingResult(
                started.InstanceId,
                started.Pid,
                started.ProcessName,
                ProcessBlockingOutcome.Failed,
                false,
                $"Unexpected error terminating '{started.ProcessName}' (PID {started.Pid}): {ex.Message}",
                DateTime.UtcNow);
        }
    }

    private static ProcessBlockingResult MapResult(ProcessEvent started, ProcessTerminationResult termination)
    {
        var outcome = termination.Status switch
        {
            ProcessTerminationStatus.Success => ProcessBlockingOutcome.Terminated,
            ProcessTerminationStatus.ProtectedSystemProcess => ProcessBlockingOutcome.RejectedProtected,
            ProcessTerminationStatus.AlreadyExited => ProcessBlockingOutcome.AlreadyExited,
            ProcessTerminationStatus.NotFound => ProcessBlockingOutcome.NotFound,
            ProcessTerminationStatus.AccessDenied => ProcessBlockingOutcome.AccessDenied,
            _ => ProcessBlockingOutcome.Failed
        };

        return new ProcessBlockingResult(
            started.InstanceId,
            started.Pid,
            started.ProcessName,
            outcome,
            termination.IsSuccess,
            termination.Message,
            DateTime.UtcNow);
    }
}
