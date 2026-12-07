using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

/// <summary>The single owner of sampling and distribution in a monitoring cycle.</summary>
public sealed class ProcessEventCoordinator(
    IProcessEventDetector detector, IProcessEventDispatcher dispatcher) : IProcessEventCoordinator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _lastError;
    public string? LastError => Volatile.Read(ref _lastError);

    public async Task PollAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var errors = new List<string>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<ProcessEvent> events = [];
            try
            {
                events = detector.Sample();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"Unable to sample processes: {ex.Message}");
            }

            // Even a failed/unchanged sample must allow pending history writes to retry.
            errors.AddRange(await dispatcher.DispatchAsync(events, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            Volatile.Write(ref _lastError, errors.Count == 0 ? null : string.Join(Environment.NewLine, errors));
            _gate.Release();
        }
    }
}
