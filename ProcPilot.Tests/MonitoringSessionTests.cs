using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class MonitoringSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_CancelsPollAndDrainsPendingHistoryEvenAfterTimeout(bool blocked)
    {
        var storage = new MemoryHistoryService { AddFailures = 1 };
        using var provider = new ServiceCollection()
            .AddSingleton<IProcessExecutionHistoryService>(storage).BuildServiceProvider();
        var history = new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>());
        var now = DateTime.UtcNow;
        await history.HandleAsync([new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started,
            12, "editor", now, now)]);
        Assert.Equal(1, history.PendingWriteCount);

        var poll = new ControlledPoll(blocked);
        var session = new MonitoringSession(poll, new ProcessEventDispatcher([history]), history);
        session.Start();
        await poll.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (blocked)
        {
            try
            {
                await Assert.ThrowsAsync<TimeoutException>(() => session.StopAsync(TimeSpan.FromMilliseconds(50)));
                Assert.Empty(storage.Entries);
            }
            finally
            {
                poll.Release.TrySetResult();
            }
        }
        await session.StopAsync(TimeSpan.FromSeconds(5));
        Assert.True(poll.Token.IsCancellationRequested);
        Assert.Single(storage.Entries);
        Assert.Equal(0, history.PendingWriteCount);
    }

    private sealed class ControlledPoll(bool blocked) : IProcessEventCoordinator
    {
        public string? LastError => null;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }

        public Task PollAsync(CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            Entered.TrySetResult();
            return blocked ? Release.Task : Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
