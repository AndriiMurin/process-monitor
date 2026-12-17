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
    public async Task LockedDatabase_RetriesPendingStartAndExitAfterWriterReleasesLock()
    {
        var path = Path.GetTempFileName();
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path, DefaultTimeout = 1, Pooling = false
            }.ToString();
            await using var provider = new ServiceCollection().AddInfrastructure(connectionString)
                .BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            var history = provider.GetRequiredService<IProcessHistoryCoordinator>();
            var now = DateTime.UtcNow;
            var start = new ProcessEvent(Guid.NewGuid(), ProcessEventType.Started, 25, "editor", now, now);
            var exit = start with { Type = ProcessEventType.Exited, OccurredAt = now.AddSeconds(3) };
            await using (var writer = new SqliteConnection(connectionString))
            {
                await writer.OpenAsync();
                using var transaction = writer.BeginTransaction(deferred: false);
                await history.HandleAsync([start, exit]);
                Assert.NotNull(history.LastError);
                Assert.Equal(1, history.PendingWriteCount);
                transaction.Rollback();
            }
            await history.FlushAsync();
            await history.FlushAsync();
            Assert.Null(history.LastError);
            Assert.Equal(0, history.PendingWriteCount);
            var row = await db.ProcessExecutions.SingleAsync();
            Assert.Equal(start.InstanceId, row.InstanceId);
            Assert.Equal(exit.OccurredAt, row.EndedAt);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(false, -1)]
    public async Task Restart_ClosesOnlyExactBaselineMatch_AndRetriesSqliteErrors(bool unavailable, int offset)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var source = new ControlledMonitoring();
        var clock = new ManualClock();
        var observer = new ObservingHandler();
        ServiceProvider Session()
        {
            var services = new ServiceCollection();
            services.AddInfrastructure("DataSource=:memory:");
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
            services.AddSingleton<IProcessMonitoringService>(source);
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IProcessEventHandler>(observer);
            return services.BuildServiceProvider();
        }

        var start = clock.Now.UtcDateTime;
        var process = new ProcessSnapshot { Pid = 42, Name = "editor", StartedAt = start };
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync();
        await using (var first = Session())
        {
            var events = first.GetRequiredService<IProcessEventCoordinator>();
            await events.PollAsync();
            source.Processes = [process];
            await events.PollAsync();
        }
        var original = await db.ProcessExecutions.AsNoTracking().SingleAsync();
        observer.Events.Clear();
        process.StartedAt = offset < 0 ? null : start.AddTicks(offset);
        await using var second = Session();
        var pipeline = second.GetRequiredService<IProcessEventCoordinator>();
        var history = second.GetRequiredService<IProcessHistoryCoordinator>();
        if (unavailable)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ProcessExecutions RENAME TO Unavailable");
        await pipeline.PollAsync();
        Assert.Empty(observer.Events);
        clock.Now = clock.Now.AddMinutes(2);
        source.Processes = [];
        await pipeline.PollAsync();
        if (unavailable)
        {
            Assert.NotNull(history.LastError);
            Assert.Equal(1, history.PendingWriteCount);
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Unavailable RENAME TO ProcessExecutions");
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER fail_update BEFORE UPDATE ON ProcessExecutions BEGIN SELECT RAISE(ABORT, 'busy'); END");
            await pipeline.PollAsync();
            Assert.NotNull(history.LastError);
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_update");
        }
        clock.Now = clock.Now.AddMinutes(1);
        await pipeline.PollAsync();
        Assert.Null(history.LastError);
        Assert.Equal(0, history.PendingWriteCount);
        Assert.Equal(ProcessEventType.Exited, Assert.Single(observer.Events).Type);
        var row = await db.ProcessExecutions.AsNoTracking().SingleAsync();
        Assert.Equal(original.Id, row.Id);
        Assert.Equal(original.InstanceId, row.InstanceId);
        Assert.Equal(offset == 0 ? start.AddMinutes(2) : (DateTime?)null, row.EndedAt);
    }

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
