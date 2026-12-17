using System.Diagnostics;
using ProcPilot.Application.Interfaces;

namespace ProcPilot.Infrastructure.Services;

public sealed class MonitoringSession(
    IProcessEventCoordinator coordinator,
    IProcessEventDispatcher dispatcher,
    IProcessHistoryCoordinator history)
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;
    private Task? _stopping;

    public void Start()
    {
        lock (_stop)
        {
            if (_worker is not null || _stopping is not null)
                throw new InvalidOperationException("Monitoring already started or stopped.");
            _worker = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                await coordinator.PollAsync(token).ConfigureAwait(false);
                if (coordinator.LastError is string error) Trace.TraceWarning(error);
                if (history.LastError is string historyError) Trace.TraceWarning(historyError);
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceError($"Monitoring stopped: {ex}");
        }
        finally
        {
            using var flush = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var errors = await dispatcher.DispatchAsync([], flush.Token).ConfigureAwait(false);
                foreach (var error in errors) Trace.TraceWarning(error);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Unable to drain process events: {ex.Message}");
            }
            try
            {
                await history.FlushAsync(flush.Token).ConfigureAwait(false);
                if (history.LastError is string error) Trace.TraceWarning(error);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Unable to flush process history: {ex.Message}");
            }
        }
    }

    public Task StopAsync(TimeSpan timeout)
    {
        // A synchronous SQLite call may outlive cancellation. Keep its scope alive.
        lock (_stop)
        {
            _stopping ??= Task.Run(StopCoreAsync);
            return _stopping.WaitAsync(timeout);
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (_worker is not null) await _worker.ConfigureAwait(false);
            }
            finally
            {
                _stop.Dispose();
            }
        }
    }
}
