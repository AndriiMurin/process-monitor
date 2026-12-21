using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure;
using ProcPilot.Infrastructure.Database;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ProcessBlockingCoordinatorTests
{
    [Fact]
    public async Task HandleAsync_TerminatesMatchingProcess_WithCaseAndExeNormalization()
    {
        var blocked = new StubBlockedProcessService
        {
            Entries = [new BlockedProcess { Id = 1, ProcessName = "  NotePad.EXE ", IsEnabled = true }]
        };
        var control = new StubProcessControlService((_, _, _) =>
            new ProcessTerminationResult(true, ProcessTerminationStatus.Success, "Terminated"));

        await using var provider = BuildProvider(blocked);
        var coordinator = new ProcessBlockingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), control);
        var raised = new List<ProcessBlockingResult>();
        coordinator.ProcessBlocked += (_, r) => raised.Add(r);

        var startedAt = new DateTime(2026, 12, 22, 0, 10, 0, DateTimeKind.Utc);
        var instanceId = Guid.NewGuid();
        await coordinator.HandleAsync([
            new ProcessEvent(instanceId, ProcessEventType.Started, 4321, "notepad", startedAt, startedAt)
        ]);

        var call = Assert.Single(control.Calls);
        Assert.Equal((4321, "notepad", startedAt), call);

        var result = Assert.Single(raised);
        Assert.True(result.IsSuccess);
        Assert.Equal(ProcessBlockingOutcome.Terminated, result.Outcome);
        Assert.Equal(instanceId, result.InstanceId);
        Assert.Single(coordinator.RecentResults);
    }

    [Fact]
    public async Task HandleAsync_IgnoresNonMatchingAndInactiveRules()
    {
        var blocked = new StubBlockedProcessService
        {
            Entries =
            [
                new BlockedProcess { Id = 1, ProcessName = "notepad.exe", IsEnabled = false },
                new BlockedProcess { Id = 2, ProcessName = "calc.exe", IsEnabled = true }
            ]
        };
        var control = new StubProcessControlService((_, _, _) =>
            new ProcessTerminationResult(true, ProcessTerminationStatus.Success, "Terminated"));

        await using var provider = BuildProvider(blocked);
        var coordinator = new ProcessBlockingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), control);

        var now = DateTime.UtcNow;
        await coordinator.HandleAsync([
            new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started, 100, "notepad", now, now),
            new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started, 101, "explorer", now, now)
        ]);

        Assert.Empty(control.Calls);
        Assert.Empty(coordinator.RecentResults);
    }

    [Fact]
    public async Task HandleAsync_PreventsDuplicateAttemptsForSameInstanceAcrossCycles()
    {
        var blocked = new StubBlockedProcessService
        {
            Entries = [new BlockedProcess { Id = 1, ProcessName = "app.exe", IsEnabled = true }]
        };
        var control = new StubProcessControlService((_, _, _) =>
            new ProcessTerminationResult(false, ProcessTerminationStatus.AccessDenied, "Access denied"));

        await using var provider = BuildProvider(blocked);
        var coordinator = new ProcessBlockingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), control);

        var instanceId = Guid.NewGuid();
        var started = new ProcessEvent(instanceId, ProcessEventType.Started, 555, "app", DateTime.UtcNow, DateTime.UtcNow);

        await coordinator.HandleAsync([started]);
        await coordinator.HandleAsync([started]);

        Assert.Single(control.Calls);
        Assert.Equal(ProcessBlockingOutcome.AccessDenied, Assert.Single(coordinator.RecentResults).Outcome);

        // Once the process exits and a new instance (even reusing the same PID) starts, it is handled again.
        await coordinator.HandleAsync([started with { Type = ProcessEventType.Exited }]);
        await coordinator.HandleAsync([started with { InstanceId = Guid.NewGuid() }]);
        Assert.Equal(2, control.Calls.Count);
    }

    [Fact]
    public async Task HandleAsync_RecordsAlreadyExitedWithoutCallingKill_WhenExitedInSameBatch()
    {
        var blocked = new StubBlockedProcessService
        {
            Entries = [new BlockedProcess { Id = 1, ProcessName = "shortlived", IsEnabled = true }]
        };
        var control = new StubProcessControlService((_, _, _) =>
            new ProcessTerminationResult(true, ProcessTerminationStatus.Success, "Terminated"));

        await using var provider = BuildProvider(blocked);
        var coordinator = new ProcessBlockingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), control);

        var instanceId = Guid.NewGuid();
        var t = DateTime.UtcNow;
        await coordinator.HandleAsync([
            new ProcessEvent(instanceId, ProcessEventType.Started, 777, "shortlived", t, t),
            new ProcessEvent(instanceId, ProcessEventType.Exited, 777, "shortlived", t, t.AddMilliseconds(50))
        ]);

        Assert.Empty(control.Calls);
        var result = Assert.Single(coordinator.RecentResults);
        Assert.False(result.IsSuccess);
        Assert.Equal(ProcessBlockingOutcome.AlreadyExited, result.Outcome);
    }

    [Theory]
    [InlineData(ProcessTerminationStatus.ProtectedSystemProcess, ProcessBlockingOutcome.RejectedProtected, false)]
    [InlineData(ProcessTerminationStatus.AlreadyExited, ProcessBlockingOutcome.AlreadyExited, false)]
    [InlineData(ProcessTerminationStatus.NotFound, ProcessBlockingOutcome.NotFound, false)]
    [InlineData(ProcessTerminationStatus.AccessDenied, ProcessBlockingOutcome.AccessDenied, false)]
    [InlineData(ProcessTerminationStatus.Failed, ProcessBlockingOutcome.Failed, false)]
    public async Task HandleAsync_MapsControlOutcomesCleanly(
        ProcessTerminationStatus terminationStatus,
        ProcessBlockingOutcome expectedOutcome,
        bool expectedSuccess)
    {
        var blocked = new StubBlockedProcessService
        {
            Entries = [new BlockedProcess { Id = 1, ProcessName = "target", IsEnabled = true }]
        };
        var control = new StubProcessControlService((_, _, _) =>
            new ProcessTerminationResult(expectedSuccess, terminationStatus, "Details"));

        await using var provider = BuildProvider(blocked);
        var coordinator = new ProcessBlockingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), control);

        var now = DateTime.UtcNow;
        await coordinator.HandleAsync([new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started, 888, "target", now, now)]);

        var result = Assert.Single(coordinator.RecentResults);
        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(expectedSuccess, result.IsSuccess);
    }

    [Fact]
    public async Task SetEnabled_DisablesAutoBlockingWithoutRemovingRules()
    {
        var blocked = new StubBlockedProcessService
        {
            Entries = [new BlockedProcess { Id = 1, ProcessName = "notepad", IsEnabled = true }]
        };
        var control = new StubProcessControlService((_, _, _) =>
            new ProcessTerminationResult(true, ProcessTerminationStatus.Success, "Terminated"));

        await using var provider = BuildProvider(blocked);
        var coordinator = new ProcessBlockingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), control);

        coordinator.SetEnabled(false);
        Assert.False(coordinator.IsEnabled);

        var now = DateTime.UtcNow;
        await coordinator.HandleAsync([new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started, 900, "notepad", now, now)]);
        Assert.Empty(control.Calls);
        Assert.Single(blocked.Entries);

        coordinator.SetEnabled(true);
        await coordinator.HandleAsync([new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started, 901, "notepad", now, now)]);
        Assert.Single(control.Calls);
    }

    [Fact]
    public async Task Pipeline_DatabaseErrorInBlocking_DoesNotStopMonitoringOrHistory()
    {
        var blocked = new StubBlockedProcessService { ThrowOnGetAll = true };
        var control = new StubProcessControlService((_, _, _) =>
            new ProcessTerminationResult(true, ProcessTerminationStatus.Success, "Terminated"));
        var history = new MemoryHistoryService();

        await using var provider = new ServiceCollection()
            .AddSingleton<IBlockedProcessService>(blocked)
            .AddSingleton<IProcessExecutionHistoryService>(history)
            .BuildServiceProvider();

        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var blocking = new ProcessBlockingCoordinator(scopes, control);
        var historyCoordinator = new ProcessHistoryCoordinator(scopes);
        var detector = new ScriptedEventDetector
        {
            Events = [new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started, 123, "notepad", DateTime.UtcNow, DateTime.UtcNow)]
        };
        var coordinator = new ProcessEventCoordinator(detector, new ProcessEventDispatcher([blocking, historyCoordinator]));

        await coordinator.PollAsync();

        Assert.NotNull(blocking.LastError);
        Assert.NotNull(coordinator.LastError);
        Assert.Empty(control.Calls);
        Assert.Single(history.Entries);
    }

    [Fact]
    public async Task EndToEnd_ControlledProcessIsTerminatedAndPreservedInHistory()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        await using var provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(connection))
            .AddSingleton<IProcessMonitoringService, ProcessMonitoringService>()
            .AddSingleton<IProcessEventDetector, ProcessEventDetector>()
            .AddSingleton<IProcessHistoryCoordinator, ProcessHistoryCoordinator>()
            .AddSingleton<IProcessEventHandler>(p => p.GetRequiredService<IProcessHistoryCoordinator>())
            .AddSingleton<IProcessControlService, ProcessControlService>()
            .AddSingleton<IProcessBlockingCoordinator, ProcessBlockingCoordinator>()
            .AddSingleton<IProcessEventHandler>(p => p.GetRequiredService<IProcessBlockingCoordinator>())
            .AddSingleton<IProcessEventDispatcher, ProcessEventDispatcher>()
            .AddSingleton<IProcessEventCoordinator, ProcessEventCoordinator>()
            .AddScoped<IBlockedProcessService, BlockedProcessService>()
            .AddScoped<IProcessExecutionHistoryService, ProcessExecutionHistoryService>()
            .BuildServiceProvider();

        await using (var initScope = provider.CreateAsyncScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            var blocked = initScope.ServiceProvider.GetRequiredService<IBlockedProcessService>();
            await blocked.AddAsync("powershell.exe", isEnabled: true);
        }

        var coordinator = provider.GetRequiredService<IProcessEventCoordinator>();
        var blocking = provider.GetRequiredService<IProcessBlockingCoordinator>();

        // Establish baseline before launching controlled test process.
        await coordinator.PollAsync();

        using var testProcess = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start controlled test process.");

        try
        {
            // Poll until detector observes the new powershell instance and blocks it.
            for (var i = 0; i < 5 && blocking.RecentResults.All(r => r.Pid != testProcess.Id); i++)
            {
                await coordinator.PollAsync();
            }

            Assert.True(testProcess.WaitForExit(3000));
            var blockedResult = Assert.Single(blocking.RecentResults, r => r.Pid == testProcess.Id);
            Assert.True(blockedResult.IsSuccess);
            Assert.Equal(ProcessBlockingOutcome.Terminated, blockedResult.Outcome);

            // Next poll detects exit and updates EndedAt in history.
            await coordinator.PollAsync();

            await using var verifyScope = provider.CreateAsyncScope();
            var history = verifyScope.ServiceProvider.GetRequiredService<IProcessExecutionHistoryService>();
            var entries = await history.GetAllAsync();
            var entry = Assert.Single(entries, e => e.Pid == testProcess.Id);
            Assert.NotNull(entry.EndedAt);
        }
        finally
        {
            if (!testProcess.HasExited)
            {
                testProcess.Kill();
            }
        }
    }

    [Fact]
    public void AddInfrastructure_RegistersProcessBlockingCoordinatorAsEventHandler()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure("DataSource=:memory:");

        using var provider = services.BuildServiceProvider();
        var blocking = provider.GetService<IProcessBlockingCoordinator>();
        var handlers = provider.GetServices<IProcessEventHandler>().ToArray();

        Assert.IsType<ProcessBlockingCoordinator>(blocking);
        Assert.Contains(handlers, h => ReferenceEquals(h, blocking));
    }

    private static ServiceProvider BuildProvider(IBlockedProcessService blockedService) =>
        new ServiceCollection()
            .AddSingleton(blockedService)
            .BuildServiceProvider();

    private sealed class StubBlockedProcessService : IBlockedProcessService
    {
        public List<BlockedProcess> Entries { get; set; } = [];
        public bool ThrowOnGetAll { get; set; }

        public Task<BlockedProcess> AddAsync(string processName, bool isEnabled = true, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BlockedProcess>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            if (ThrowOnGetAll)
            {
                throw new InvalidOperationException("SQLite database unavailable.");
            }

            return Task.FromResult<IReadOnlyList<BlockedProcess>>(Entries.ToArray());
        }

        public Task<bool> SetEnabledAsync(int id, bool isEnabled, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RemoveAsync(int id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubProcessControlService(
        Func<int, string?, DateTime?, ProcessTerminationResult> handler) : IProcessControlService
    {
        public List<(int Pid, string? ExpectedName, DateTime? ExpectedStartTime)> Calls { get; } = [];

        public ProcessTerminationResult TerminateProcess(
            int pid,
            string? expectedProcessName = null,
            DateTime? expectedStartTimeUtc = null)
        {
            Calls.Add((pid, expectedProcessName, expectedStartTimeUtc));
            return handler(pid, expectedProcessName, expectedStartTimeUtc);
        }
    }
}
