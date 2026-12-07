using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure;
using ProcPilot.Infrastructure.Database;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ProcessHistoryIntegrationTests
{
    [Fact]
    public async Task Pipeline_RecordsPidReuseAndExposesStatisticsFromSqlite()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var source = new ControlledMonitoring();
        var clock = new ManualClock();
        var services = new ServiceCollection();
        services.AddInfrastructure("DataSource=:memory:");
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        services.AddSingleton<IProcessMonitoringService>(source);
        services.AddSingleton<TimeProvider>(clock);
        var blockingModule = new ObservingHandler();
        var notificationModule = new ObservingHandler();
        services.AddSingleton<IProcessEventHandler>(blockingModule);
        services.AddSingleton<IProcessEventHandler>(notificationModule);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true, ValidateOnBuild = true
        });
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        }
        var coordinator = provider.GetRequiredService<IProcessEventCoordinator>();
        await coordinator.PollAsync(); // Empty baseline.
        source.Processes = [new ProcessSnapshot { Pid = 15, Name = "editor", StartedAt = clock.Now.UtcDateTime }];
        await coordinator.PollAsync();
        await coordinator.PollAsync(); // No duplicate.
        clock.Now = clock.Now.AddMinutes(2);
        source.Processes = [new ProcessSnapshot { Pid = 15, Name = "editor", StartedAt = clock.Now.UtcDateTime }];
        await coordinator.PollAsync(); // Old process exits; same PID starts a new instance.
        clock.Now = clock.Now.AddMinutes(3);
        source.Processes = [];
        await coordinator.PollAsync();
        Assert.Null(coordinator.LastError);
        Assert.Null(provider.GetRequiredService<IProcessHistoryCoordinator>().LastError);
        Assert.Contains(provider.GetRequiredService<IProcessHistoryCoordinator>(),
            provider.GetServices<IProcessEventHandler>());
        Assert.Equal(4, blockingModule.Events.Count);
        Assert.Equal(blockingModule.Events.ToArray(), notificationModule.Events.ToArray());

        await using var readScope = provider.CreateAsyncScope();
        var history = readScope.ServiceProvider.GetRequiredService<IProcessExecutionHistoryService>();
        var rows = await history.GetAllAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, e => Assert.NotNull(e.EndedAt));
        Assert.Equal(2, rows.Select(e => e.InstanceId).Distinct().Count());
        var stats = await readScope.ServiceProvider.GetRequiredService<IProcessHistoryStatisticsService>()
            .GetStatisticsAsync(" EDITOR ");
        Assert.Equal(2, stats.LaunchCount);
        Assert.Equal(TimeSpan.FromMinutes(5), stats.TotalCompletedDuration);
        Assert.Equal(clock.Now.AddMinutes(-3).UtcDateTime, stats.LastStartedAt);
    }

    [Fact]
    public async Task Migration_PreservesLegacyRowsAndUniqueIndexPreventsDuplicateInstances()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var context = new AppDbContext(options);
        await context.GetService<IMigrator>().MigrateAsync("20261126172953_AddBlockedProcesses");
        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO ProcessExecutions (ProcessName, Pid, StartedAt) VALUES ('legacy', 1, '2026-11-30 10:00:00')");
        await context.Database.MigrateAsync();
        Assert.False(context.Database.HasPendingModelChanges());
        var legacy = await context.ProcessExecutions.AsNoTracking().SingleAsync();
        Assert.Null(legacy.InstanceId);
        Assert.False(legacy.IsStartTimeEstimated);

        var instanceId = Guid.NewGuid();
        var service = new ProcessExecutionHistoryService(context);
        ProcessExecution NewEntry() => new()
        {
            InstanceId = instanceId, ProcessName = "editor", Pid = 20,
            StartedAt = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc)
        };
        var first = await service.AddExecutionAsync(NewEntry());
        var retried = await service.AddExecutionAsync(NewEntry());
        Assert.Equal(first.Id, retried.Id);
        var observedAgain = NewEntry();
        observedAgain.InstanceId = Guid.NewGuid();
        Assert.Equal(first.Id, (await service.AddExecutionAsync(observedAgain)).Id);
        Assert.Equal(2, await context.ProcessExecutions.CountAsync());
        var end = first.StartedAt.AddMinutes(2);
        await service.UpdateEndedAtAsync(first.Id, end);
        await service.UpdateEndedAtAsync(first.Id, end.AddMinutes(1));
        Assert.Equal(end, (await service.GetByProcessNameAsync("EDITOR"))[0].EndedAt);

        var duplicate = NewEntry();
        context.Add(duplicate); // Bypass the service to verify the database constraint itself.
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(duplicate).State = EntityState.Detached;
        var duplicateIdentity = NewEntry();
        duplicateIdentity.InstanceId = Guid.NewGuid();
        context.Add(duplicateIdentity);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(duplicateIdentity).State = EntityState.Detached;
        Assert.Equal(2, await context.ProcessExecutions.CountAsync());
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Test receivers stand in for independent modules; no blocking or notification policy is added here.
    private sealed class ObservingHandler : IProcessEventHandler
    {
        public List<ProcessEvent> Events { get; } = [];
        public Task HandleAsync(IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default)
        {
            Events.AddRange(events);
            return Task.CompletedTask;
        }
    }

    private sealed class ControlledMonitoring : IProcessMonitoringService
    {
        public IReadOnlyList<ProcessSnapshot> Processes { get; set; } = [];
        public IReadOnlyList<ProcessSnapshot> GetProcessList() => Processes;
        public IReadOnlyList<ProcessSnapshot> GetRunningProcess() => throw new NotSupportedException();
        public SystemResourceSnapshot GetSystemResources() => throw new NotSupportedException();
        public SystemResourceSnapshot GetSystemResources(IReadOnlyList<ProcessSnapshot> processes) => throw new NotSupportedException();
        public void TerminateProcess(int processId) => throw new NotSupportedException();
        public void StartProcess(string fileNameOrPath) => throw new NotSupportedException();
    }
}
