using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

/// <summary>Broadcasts shared batches with independent error handling for every receiver.</summary>
public sealed class ProcessEventDispatcher(IEnumerable<IProcessEventHandler> handlers) : IProcessEventDispatcher
{
    private readonly Receiver[] _receivers = handlers.Select(handler => new Receiver(handler)).ToArray();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<string>> DispatchAsync(
        IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default)
    {
        // Once sampling advances, retain the batch even if cancellation has just arrived.
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var batch = Array.AsReadOnly(events.ToArray());
            foreach (var receiver in _receivers) receiver.Pending.Enqueue(batch);

            // Each receiver keeps observation order. Separate receivers can await independently.
            var errors = await Task.WhenAll(_receivers.Select(receiver => DeliverAsync(receiver, cancellationToken)))
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return errors.Where(error => error is not null).Select(error => error!).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<string?> DeliverAsync(Receiver receiver, CancellationToken token)
    {
        var errors = new List<string>();
        while (receiver.Pending.TryPeek(out var events))
        {
            if (token.IsCancellationRequested) break;
            try
            {
                await receiver.Handler.HandleAsync(events, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Retry only this receiver's unfinished batch on the next dispatch/flush.
                break;
            }
            catch (Exception ex)
            {
                errors.Add($"{receiver.Handler.GetType().Name}: {ex.Message}");
            }
            receiver.Pending.Dequeue();
        }
        return errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
    }

    private sealed class Receiver(IProcessEventHandler handler)
    {
        public IProcessEventHandler Handler { get; } = handler;
        public Queue<IReadOnlyList<ProcessEvent>> Pending { get; } = new();
    }
}
