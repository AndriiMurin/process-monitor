using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ProcessEventDistributionTests
{
    private static readonly ProcessEvent Start = new(
        Guid.NewGuid(), ProcessEventType.Started, 42, "editor", null, DateTime.UtcNow);

    [Fact]
    public async Task Pipeline_BroadcastsStartsAndExitsWithOneScanPerCycleAndNoDuplicates()
    {
        var source = new ControlledMonitoring { Processes = [new() { Pid = 1, Name = "baseline" }] };
        var first = new RecordingHandler();
        var second = new RecordingHandler();
        var coordinator = new ProcessEventCoordinator(new ProcessEventDetector(source),
            new ProcessEventDispatcher([first, second]));

        await coordinator.PollAsync();
        Assert.Empty(first.Events);
        source.Processes = [new() { Pid = 1 }, new() { Pid = 42, Name = "editor" }];
        await coordinator.PollAsync();
        await coordinator.PollAsync();
        var started = Assert.Single(first.Events);
        Assert.Equal(ProcessEventType.Started, started.Type);
        source.Processes = [new() { Pid = 1 }];
        await coordinator.PollAsync();
        await coordinator.PollAsync();

        Assert.Equal(5, source.ScanCount);
        Assert.Equal(first.Events.ToArray(), second.Events.ToArray());
        Assert.Equal(2, first.Events.Count);
        Assert.Equal(ProcessEventType.Exited, first.Events[1].Type);
        Assert.Equal(started.InstanceId, first.Events[1].InstanceId);
        Assert.Same(first.Batches[1], second.Batches[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatcher_IsolatesSynchronousAndAsynchronousErrors(bool asynchronous)
    {
        var first = new RecordingHandler();
        var last = new RecordingHandler();
        var failing = new CallbackHandler((_, _) => asynchronous
            ? FailAsync() : throw new InvalidOperationException("receiver failed"));
        var dispatcher = new ProcessEventDispatcher([first, failing, last]);
        var errors = await dispatcher.DispatchAsync([Start]);
        Assert.Contains("receiver failed", Assert.Single(errors));
        Assert.Equal(Start, Assert.Single(first.Events));
        Assert.Equal(Start, Assert.Single(last.Events));
        await dispatcher.DispatchAsync([Start with { Type = ProcessEventType.Exited }]);
        Assert.Equal(2, last.Events.Count);

        static async Task FailAsync()
        {
            await Task.Yield();
            throw new InvalidOperationException("receiver failed");
        }
    }

    [Fact]
    public async Task Dispatcher_ReceiverCancellationWithoutAppCancellationIsAnIsolatedError()
    {
        var healthy = new RecordingHandler();
        var dispatcher = new ProcessEventDispatcher([
            new CallbackHandler((_, _) => throw new OperationCanceledException("receiver cancelled")), healthy]);
        Assert.Single(await dispatcher.DispatchAsync([Start]));
        Assert.Single(healthy.Events);
    }

    [Fact]
    public async Task Dispatcher_CancelledBatchIsRetriedOnlyForUnfinishedReceivers()
    {
        using var cancellation = new CancellationTokenSource();
        var successful = new RecordingHandler();
        var retried = new RecordingHandler();
        var attempts = 0;
        var cancelling = new CallbackHandler(async (events, token) =>
        {
            if (++attempts == 1)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            await retried.HandleAsync(events, token);
        });
        var dispatcher = new ProcessEventDispatcher([successful, cancelling]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.DispatchAsync([Start], cancellation.Token));
        await dispatcher.DispatchAsync([]); // Shutdown flush does not sample again.
        Assert.Equal(Start, Assert.Single(successful.Events));
        Assert.Equal(Start, Assert.Single(retried.Events));
    }

    [Fact]
    public async Task Pipeline_CancellationAfterSamplingRetainsEventsUntilFlush()
    {
        using var cancellation = new CancellationTokenSource();
        var detector = new CallbackDetector(() =>
        {
            cancellation.Cancel();
            return [Start];
        });
        var receiver = new RecordingHandler();
        var dispatcher = new ProcessEventDispatcher([receiver]);
        var coordinator = new ProcessEventCoordinator(detector, dispatcher);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.PollAsync(cancellation.Token));
        Assert.Empty(receiver.Events);
        await dispatcher.DispatchAsync([]);
        Assert.Equal(Start, Assert.Single(receiver.Events));
    }

    [Fact]
    public async Task Pipeline_ConcurrentPollsWaitAndCancelledWaiterDoesNotSample()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ControlledMonitoring();
        var handler = new CallbackHandler(async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        var coordinator = new ProcessEventCoordinator(new ProcessEventDetector(source), new ProcessEventDispatcher([handler]));
        var first = coordinator.PollAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var cancelled = coordinator.PollAsync(cancellation.Token);
        var second = coordinator.PollAsync();
        try
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.False(second.IsCompleted);
            Assert.Equal(1, source.ScanCount);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(2, source.ScanCount);
    }

    [Fact]
    public async Task Pipeline_FailedSampleStillRetriesHistoryAndContinuesAfterReceiverError()
    {
        var history = new MemoryHistoryService { CompletionFailures = 1 };
        using var provider = new ServiceCollection()
            .AddSingleton<IProcessExecutionHistoryService>(history).BuildServiceProvider();
        var historyHandler = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        var source = new ScriptedEventDetector { Events = [Start, Start with { Type = ProcessEventType.Exited }] };
        var recorder = new RecordingHandler();
        var coordinator = new ProcessEventCoordinator(source, new ProcessEventDispatcher([
            new CallbackHandler((_, _) => throw new InvalidOperationException("failed receiver")),
            historyHandler, recorder]));

        await coordinator.PollAsync();
        Assert.Equal(1, historyHandler.PendingWriteCount);
        Assert.Equal(2, recorder.Events.Count);
        source.Fail = true;
        await coordinator.PollAsync();
        Assert.Contains("sample", coordinator.LastError);
        Assert.NotNull(Assert.Single(history.Entries).EndedAt);
        Assert.Equal(0, historyHandler.PendingWriteCount);
    }

    [Fact]
    public async Task Dispatcher_SlowReceiverDoesNotPreventOtherReceiversFromHandlingEvents()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ProcessEventDispatcher([
            new CallbackHandler((_, token) => release.Task.WaitAsync(token)),
            new CallbackHandler((_, _) => { received.SetResult(); return Task.CompletedTask; })]);
        var delivery = dispatcher.DispatchAsync([Start]);
        try
        {
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(delivery.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await delivery.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class RecordingHandler : IProcessEventHandler
    {
        public List<ProcessEvent> Events { get; } = [];
        public List<IReadOnlyList<ProcessEvent>> Batches { get; } = [];
        public Task HandleAsync(IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default)
        {
            Batches.Add(events);
            Events.AddRange(events);
            return Task.CompletedTask;
        }
    }

    private sealed class CallbackHandler(Func<IReadOnlyList<ProcessEvent>, CancellationToken, Task> handle) : IProcessEventHandler
    {
        public Task HandleAsync(IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default) =>
            handle(events, cancellationToken);
    }

    private sealed class CallbackDetector(Func<IReadOnlyList<ProcessEvent>> sample) : IProcessEventDetector
    {
        public IReadOnlyList<ProcessEvent> Sample() => sample();
    }

    private sealed class ControlledMonitoring : IProcessMonitoringService
    {
        public SystemResourceSnapshot GetSystemResources(IReadOnlyList<ProcessSnapshot> processes)
        {
            return GetSystemResources();
        }
        public IReadOnlyList<ProcessSnapshot> Processes { get; set; } = [];
        public int ScanCount { get; private set; }
        public IReadOnlyList<ProcessSnapshot> GetProcessList() { ScanCount++; return Processes; }
        public IReadOnlyList<ProcessSnapshot> GetRunningProcess() => throw new NotSupportedException();
        public SystemResourceSnapshot GetSystemResources() => throw new NotSupportedException();
        public void TerminateProcess(int processId) => throw new NotSupportedException();
        public void StartProcess(string fileNameOrPath) => throw new NotSupportedException();
    }
}
