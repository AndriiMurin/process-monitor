using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ProcessHistoryCoordinatorTests
{
    private static readonly DateTime Start = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private static ProcessEvent Started(int pid = 42) =>
        new(Guid.NewGuid(), ProcessEventType.Started, pid, "editor", Start, Start);
    private static ProcessEvent Exited(ProcessEvent start) =>
        start with { Type = ProcessEventType.Exited, OccurredAt = Start.AddMinutes(5) };

    private static ServiceProvider Provider(MemoryHistoryService history) =>
        new ServiceCollection().AddSingleton<IProcessExecutionHistoryService>(history).BuildServiceProvider();

    [Fact]
    public async Task Handle_PersistsStartAndEndOnceEvenWhenEventsAreRepeated()
    {
        var history = new MemoryHistoryService();
        var source = new ScriptedEventDetector();
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        var start = Started();
        source.Events = [start, start];
        await coordinator.HandleAsync(source.Sample());
        Assert.Null(Assert.Single(history.Entries).EndedAt);
        source.Events = [Exited(start), Exited(start)];
        await coordinator.HandleAsync(source.Sample());
        source.Events = [start, Exited(start)];
        await coordinator.HandleAsync(source.Sample());
        var execution = Assert.Single(history.Entries);
        Assert.Equal(start.InstanceId, execution.InstanceId);
        Assert.Equal(Start.AddMinutes(5), execution.EndedAt);
        Assert.Equal(0, coordinator.PendingWriteCount);
        Assert.Null(coordinator.LastError);
    }

    [Fact]
    public async Task Handle_RetriesFailedInsertAndExitWithoutBlockingOtherProcesses()
    {
        var history = new MemoryHistoryService { AddFailures = 1 };
        var first = Started(1);
        var second = Started(2);
        var source = new ScriptedEventDetector { Events = [first, second] };
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        await coordinator.HandleAsync(source.Sample());
        Assert.Equal(2, Assert.Single(history.Entries).Pid);
        Assert.Equal(1, coordinator.PendingWriteCount);
        Assert.NotNull(coordinator.LastError);
        source.Events = [Exited(first)];
        await coordinator.HandleAsync(source.Sample());
        Assert.Equal(2, history.Entries.Count);
        Assert.NotNull(history.Entries.Single(e => e.Pid == 1).EndedAt);
        Assert.Null(coordinator.LastError);
        Assert.Equal(0, coordinator.PendingWriteCount);
    }

    [Fact]
    public async Task Handle_RetryAfterLostInsertResponseDoesNotDuplicateHistory()
    {
        var history = new MemoryHistoryService { LoseNextInsertResponse = true };
        var start = Started();
        var source = new ScriptedEventDetector { Events = [start] };
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        await coordinator.HandleAsync(source.Sample());
        Assert.Single(history.Entries);
        Assert.Equal(1, coordinator.PendingWriteCount);
        source.Events = [Exited(start)];
        await coordinator.HandleAsync(source.Sample());
        Assert.NotNull(Assert.Single(history.Entries).EndedAt);
        Assert.Equal(2, history.AddCalls);
    }

    [Fact]
    public async Task Handle_RetriesCompletionWithoutNewEvents()
    {
        var history = new MemoryHistoryService { CompletionFailures = 1 };
        var start = Started();
        var source = new ScriptedEventDetector { Events = [start, Exited(start)] };
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        await coordinator.HandleAsync(source.Sample());
        Assert.Equal(1, coordinator.PendingWriteCount);
        source.Events = [];
        await coordinator.HandleAsync(source.Sample());
        Assert.NotNull(Assert.Single(history.Entries).EndedAt);
        Assert.Equal(1, history.AddCalls);
        Assert.Equal(0, coordinator.PendingWriteCount);
        Assert.Null(coordinator.LastError);
    }

    [Fact]
    public async Task Handle_MissingDetailsUseObservedStartAndKeepTheSameInstanceOnExit()
    {
        var history = new MemoryHistoryService();
        var start = Started() with { ProcessName = "", StartedAt = null };
        var source = new ScriptedEventDetector { Events = [start] };
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        await coordinator.HandleAsync(source.Sample());
        source.Events = [Exited(start) with { StartedAt = Start, ProcessName = "editor" }];
        await coordinator.HandleAsync(source.Sample());
        var execution = Assert.Single(history.Entries);
        Assert.Equal("Unknown (PID 42)", execution.ProcessName);
        Assert.Equal(Start, execution.StartedAt);
        Assert.True(execution.IsStartTimeEstimated);
        Assert.NotNull(execution.EndedAt);
    }

    [Fact]
    public async Task Handle_CancellationRetainsPendingEventsForRetry()
    {
        var history = new MemoryHistoryService { CancelNextInsert = true };
        var source = new ScriptedEventDetector { Events = [Started()] };
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.HandleAsync(source.Sample()));
        Assert.Equal(1, coordinator.PendingWriteCount);
        await coordinator.HandleAsync(source.Sample());
        Assert.Single(history.Entries);
        Assert.Equal(0, coordinator.PendingWriteCount);
    }

    [Fact]
    public async Task Restore_SkipsAmbiguousEstimatedAndClosedExecutions()
    {
        var history = new MemoryHistoryService { ReadFailures = 1 };
        var start = Started();
        var detector = new ScriptedEventDetector
        {
            Baseline = new Dictionary<Guid, (int, DateTime)> { [start.InstanceId] = (start.Pid, Start) }
        };
        for (int id = 1; id <= 4; id++)
            history.Entries.Add(new ProcessExecution
            {
                Id = id, InstanceId = Guid.NewGuid(), Pid = start.Pid, StartedAt = Start,
                IsStartTimeEstimated = id == 3, EndedAt = id == 4 ? Start : null
            });
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), detector);
        await coordinator.FlushAsync();
        Assert.NotNull(coordinator.LastError);
        await coordinator.HandleAsync([Exited(start)]);
        Assert.Null(coordinator.LastError);
        Assert.All(history.Entries.Take(3), row => Assert.Null(row.EndedAt));
        Assert.Equal(Start, history.Entries.Last().EndedAt);
        Assert.Equal(0, history.AddCalls);
    }

    [Fact]
    public async Task Handle_ExitOfBaselineProcessDoesNotInventAStart()
    {
        var history = new MemoryHistoryService();
        var source = new ScriptedEventDetector { Events = [Exited(Started())] };
        using var provider = Provider(history);
        var coordinator = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        await coordinator.HandleAsync(source.Sample());
        Assert.Empty(history.Entries);
    }
}
