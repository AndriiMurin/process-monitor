using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure;
using ProcPilot.Infrastructure.Database;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class NotificationRuleServiceTests
{
    [Fact]
    public async Task CrudOperations_AddReadUpdateDelete_WorkCorrectly()
    {
        await using var setup = await TestDbSetup.CreateAsync();
        var service = new NotificationRuleService(setup.Context);

        var added = await service.AddRuleAsync("  Notepad.EXE ");
        Assert.True(added.Id > 0);
        Assert.Equal("notepad", added.ProcessName);
        Assert.True(added.IsEnabled);

        var inactive = await service.AddRuleAsync("calc", isEnabled: false);
        var all = await service.GetAllRulesAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal("calc", all[0].ProcessName);
        Assert.Equal("notepad", all[1].ProcessName);

        var active = await service.GetActiveRulesAsync();
        Assert.Single(active);
        Assert.Equal("notepad", active[0].ProcessName);

        var updated = await service.UpdateRuleAsync(inactive.Id, "Calculator.exe", true);
        Assert.NotNull(updated);
        Assert.Equal("calculator", updated.ProcessName);
        Assert.True(updated.IsEnabled);

        var activeAfterUpdate = await service.GetActiveRulesAsync();
        Assert.Equal(2, activeAfterUpdate.Count);

        Assert.Null(await service.UpdateRuleAsync(99999, "missing", true));
        Assert.True(await service.DeleteRuleAsync(added.Id));
        Assert.False(await service.DeleteRuleAsync(added.Id));

        var remaining = await service.GetAllRulesAsync();
        Assert.Equal("calculator", Assert.Single(remaining).ProcessName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".exe")]
    [InlineData("   .EXE")]
    [InlineData("folder\\app.exe")]
    [InlineData("folder/app.exe")]
    [InlineData("bad*name.exe")]
    public async Task AddRuleAsync_RejectsInvalidProcessNames(string invalidName)
    {
        await using var setup = await TestDbSetup.CreateAsync();
        var service = new NotificationRuleService(setup.Context);

        await Assert.ThrowsAsync<ArgumentException>(() => service.AddRuleAsync(invalidName));
    }

    [Fact]
    public async Task AddAndUpdateRuleAsync_RejectDuplicates_IgnoringCaseAndExeSuffix()
    {
        await using var setup = await TestDbSetup.CreateAsync();
        var service = new NotificationRuleService(setup.Context);

        var first = await service.AddRuleAsync("Notepad.exe");
        var second = await service.AddRuleAsync("code");

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddRuleAsync("NOTEPAD"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddRuleAsync("notepad.EXE"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateRuleAsync(second.Id, "notepad.exe", true));

        // Updating a rule with its own normalized name must succeed (e.g. toggling active state).
        var toggled = await service.UpdateRuleAsync(first.Id, "NOTEPAD.EXE", false);
        Assert.NotNull(toggled);
        Assert.False(toggled.IsEnabled);
    }

    [Fact]
    public async Task ShouldNotifyProcessAsync_RespectsGlobalSettingAndRuleStateAndFormat()
    {
        await using var setup = await TestDbSetup.CreateAsync();
        var service = new NotificationRuleService(setup.Context);

        await service.AddRuleAsync("Notepad.exe", isEnabled: true);
        await service.AddRuleAsync("calc", isEnabled: false);

        Assert.True(await service.AreNotificationsEnabledAsync());
        Assert.True(await service.ShouldNotifyProcessAsync("notepad"));
        Assert.True(await service.ShouldNotifyProcessAsync("NOTEPAD.EXE"));
        Assert.False(await service.ShouldNotifyProcessAsync("calc"));
        Assert.False(await service.ShouldNotifyProcessAsync("unknown"));
        Assert.False(await service.ShouldNotifyProcessAsync(""));

        await service.SetNotificationsEnabledAsync(false);
        Assert.False(await service.AreNotificationsEnabledAsync());
        Assert.False(await service.ShouldNotifyProcessAsync("notepad"));

        // Global toggle must not delete or disable individual rules.
        Assert.Single(await service.GetActiveRulesAsync());

        await service.SetNotificationsEnabledAsync(true);
        Assert.True(await service.ShouldNotifyProcessAsync("notepad"));
    }

    [Fact]
    public async Task NotificationRules_AreIndependentFromBlockedProcesses_AndPreserveExistingDataOnMigration()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var context = new AppDbContext(options))
        {
            await context.Database.MigrateAsync("20261130211315_AddProcessInstanceTracking");

            context.ProcessExecutions.Add(new ProcessExecution
            {
                ProcessName = "notepad",
                Pid = 4242,
                StartedAt = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc)
            });
            context.BlockedProcesses.Add(new BlockedProcess
            {
                ProcessName = "notepad.exe",
                IsEnabled = true
            });
            await context.SaveChangesAsync();

            await context.Database.MigrateAsync();

            Assert.Equal(1, await context.ProcessExecutions.CountAsync());
            Assert.Equal(1, await context.BlockedProcesses.CountAsync());

            var notificationService = new NotificationRuleService(context);
            var blockedService = new BlockedProcessService(context);

            var rule = await notificationService.AddRuleAsync("notepad.exe");
            Assert.Equal("notepad", rule.ProcessName);
            Assert.Single(await blockedService.GetAllAsync());

            await notificationService.DeleteRuleAsync(rule.Id);
            Assert.Single(await blockedService.GetAllAsync());
        }
    }

    [Fact]
    public async Task SettingsAndRules_PersistAcrossApplicationRestarts()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"procpilot-notif-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";

        try
        {
            // First application session: migrate, add rules, update global setting.
            {
                var services = new ServiceCollection();
                services.AddInfrastructure(connectionString);

                await using var provider = services.BuildServiceProvider();
                await using var scope = provider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();

                var notificationService = scope.ServiceProvider.GetRequiredService<INotificationRuleService>();
                var r1 = await notificationService.AddRuleAsync("chrome.exe", isEnabled: true);
                var r2 = await notificationService.AddRuleAsync("code", isEnabled: false);
                await notificationService.UpdateRuleAsync(r1.Id, "chrome", false);
                await notificationService.UpdateRuleAsync(r2.Id, "code.exe", true);
                await notificationService.SetNotificationsEnabledAsync(false);
            }

            SqliteConnection.ClearAllPools();

            // Second application session (restart): read rules and global setting back.
            {
                var services = new ServiceCollection();
                services.AddInfrastructure(connectionString);

                await using var provider = services.BuildServiceProvider();
                await using var scope = provider.CreateAsyncScope();
                var notificationService = scope.ServiceProvider.GetRequiredService<INotificationRuleService>();

                Assert.False(await notificationService.AreNotificationsEnabledAsync());
                var all = await notificationService.GetAllRulesAsync();
                Assert.Equal(2, all.Count);
                Assert.Contains(all, r => r.ProcessName == "chrome" && !r.IsEnabled);
                Assert.Contains(all, r => r.ProcessName == "code" && r.IsEnabled);

                var active = await notificationService.GetActiveRulesAsync();
                Assert.Equal("code", Assert.Single(active).ProcessName);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task DatabaseErrors_AreWrappedInInvalidOperationExceptionWithDbInnerException()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var context = new AppDbContext(options);
        // Intentionally skip MigrateAsync so tables do not exist.
        var service = new NotificationRuleService(context);

        var readEx = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetAllRulesAsync());
        Assert.IsAssignableFrom<DbException>(readEx.InnerException);

        var writeEx = await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddRuleAsync("notepad"));
        Assert.IsAssignableFrom<DbException>(writeEx.InnerException);

        var settingsEx = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetNotificationsEnabledAsync(false));
        Assert.IsAssignableFrom<DbException>(settingsEx.InnerException);
    }

    [Fact]
    public void AddInfrastructure_RegistersNotificationRuleServiceAsScoped()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure("DataSource=:memory:");

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var service = scope.ServiceProvider.GetService<INotificationRuleService>();
        Assert.IsType<NotificationRuleService>(service);
    }

    private sealed class TestDbSetup : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public AppDbContext Context { get; }

        private TestDbSetup(SqliteConnection connection, AppDbContext context)
        {
            _connection = connection;
            Context = context;
        }

        public static async Task<TestDbSetup> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;

            var context = new AppDbContext(options);
            await context.Database.MigrateAsync();

            return new TestDbSetup(connection, context);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
