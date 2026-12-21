using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Desktop;
using ProcPilot.Desktop.Notifications;
using ProcPilot.Desktop.ViewModels;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ManualProcessTerminationUiTests
{
    [Fact]
    public async Task MainWindowViewModel_UsesProcessControlService_NotMonitoringTerminateBypass()
    {
        var startTime = new DateTime(2026, 12, 22, 0, 15, 0, DateTimeKind.Utc);
        var monitoring = new StubMonitoringService();
        var control = new RecordingControlService((_, _, _) =>
            new ProcessTerminationResult(true, ProcessTerminationStatus.Success, "Terminated"));

        var result = await RunOnDispatcherAsync(async vm =>
        {
            var row = new ProcessRowViewModel(new ProcessSnapshot
            {
                Pid = 4321,
                Name = "notepad",
                StartedAt = startTime
            });
            vm.SelectedProcess = row;

            return await vm.TerminateProcessAsync(row);
        }, monitoring, control);

        Assert.True(result.result.IsSuccess);
        Assert.False(monitoring.TerminateBypassCalled);
        var call = Assert.Single(control.Calls);
        Assert.Equal((4321, "notepad", startTime), call);
        Assert.Null(result.selectedAfter);
        Assert.Equal(string.Empty, result.errorAfter);
    }

    [Fact]
    public async Task MainWindowViewModel_ProtectedSystemProcess_IsRejectedAndSetsErrorMessage()
    {
        var monitoring = new StubMonitoringService();
        var control = new ProcessControlService();

        var result = await RunOnDispatcherAsync(async vm =>
        {
            var row = new ProcessRowViewModel(new ProcessSnapshot
            {
                Pid = Environment.ProcessId,
                Name = "svchost",
                StartedAt = DateTime.UtcNow
            });
            vm.SelectedProcess = row;

            return await vm.TerminateProcessAsync(row);
        }, monitoring, control);

        Assert.False(result.result.IsSuccess);
        Assert.Equal(ProcessTerminationStatus.ProtectedSystemProcess, result.result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.errorAfter));
        Assert.NotNull(result.selectedAfter);
    }

    [Fact]
    public async Task MainWindowViewModel_ControlledTestProcess_IsTerminatedSafely()
    {
        using var testProcess = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start controlled test process.");

        try
        {
            var monitoring = new StubMonitoringService();
            var control = new ProcessControlService();
            var startTimeUtc = testProcess.StartTime.ToUniversalTime();

            var result = await RunOnDispatcherAsync(async vm =>
            {
                var row = new ProcessRowViewModel(new ProcessSnapshot
                {
                    Pid = testProcess.Id,
                    Name = "powershell",
                    StartedAt = startTimeUtc
                });
                vm.SelectedProcess = row;

                return await vm.TerminateProcessAsync(row);
            }, monitoring, control);

            Assert.True(result.result.IsSuccess);
            Assert.Equal(ProcessTerminationStatus.Success, result.result.Status);
            Assert.True(testProcess.WaitForExit(3000));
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
    public void ProcessRowViewModel_ClearsKnownNameOnPidReuseAndUnknownSnapshot()
    {
        var t1 = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        var row = new ProcessRowViewModel(new ProcessSnapshot
        {
            Pid = 2000,
            Name = "notepad",
            StartedAt = t1
        });

        Assert.Equal("notepad", row.KnownName);
        Assert.Equal(t1, row.StartedAt);

        row.Update(new ProcessSnapshot
        {
            Pid = 2000,
            Name = string.Empty,
            StartedAt = t1.AddSeconds(5)
        }, updateMetrics: false);

        Assert.Null(row.KnownName);
        Assert.Equal(t1.AddSeconds(5), row.StartedAt);
    }

    [Fact]
    public void MainWindow_CanBeResolvedFromDiWithProcessControlService()
    {
        Exception? threadError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var services = new ServiceCollection();
                services.AddInfrastructure("DataSource=:memory:");
                services.AddSingleton<NotificationSettingsStore>();
                services.AddSingleton<ProcessNotificationService>();
                services.AddTransient<HistoryViewModel>();
                services.AddTransient<MainWindow>();

                using var provider = services.BuildServiceProvider();
                var window = provider.GetRequiredService<MainWindow>();
                Assert.IsType<MainWindowViewModel>(window.DataContext);
                (window.DataContext as IDisposable)?.Dispose();
                window.Close();
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(threadError);
    }

    private static Task<(ProcessTerminationResult result, ProcessRowViewModel? selectedAfter, string errorAfter)> RunOnDispatcherAsync(
        Func<MainWindowViewModel, Task<ProcessTerminationResult>> action,
        StubMonitoringService monitoring,
        IProcessControlService control)
    {
        var tcs = new TaskCompletionSource<(ProcessTerminationResult, ProcessRowViewModel?, string)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

            var provider = new ServiceCollection()
                .AddSingleton<IProcessExecutionHistoryService>(new MemoryHistoryService())
                .BuildServiceProvider();
            var history = new HistoryViewModel(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new ProcessHistoryCoordinator(provider.GetRequiredService<IServiceScopeFactory>()));
            var notifications = new ProcessNotificationService(new NotificationSettingsStore());
            var vm = new MainWindowViewModel(
                monitoring,
                control,
                history,
                notifications,
                new StubBlockedService());

            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    var result = await action(vm);
                    tcs.TrySetResult((result, vm.SelectedProcess, vm.ErrorMessage));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    vm.Dispose();
                    provider.Dispose();
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });

            Dispatcher.Run();
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private sealed class RecordingControlService(
        Func<int, string?, DateTime?, ProcessTerminationResult> handler) : IProcessControlService
    {
        public List<(int Pid, string? Name, DateTime? StartTime)> Calls { get; } = [];

        public ProcessTerminationResult TerminateProcess(
            int pid,
            string? expectedProcessName = null,
            DateTime? expectedStartTimeUtc = null)
        {
            Calls.Add((pid, expectedProcessName, expectedStartTimeUtc));
            return handler(pid, expectedProcessName, expectedStartTimeUtc);
        }
    }

    private sealed class StubMonitoringService : IProcessMonitoringService
    {
        public bool TerminateBypassCalled { get; private set; }

        public IReadOnlyList<ProcessSnapshot> GetProcessList() => [];
        public IReadOnlyList<ProcessSnapshot> GetRunningProcess() => [];
        public SystemResourceSnapshot GetSystemResources() => new() { SampledAtUtc = DateTime.UtcNow, SampledTimestamp = 1 };
        public SystemResourceSnapshot GetSystemResources(IReadOnlyList<ProcessSnapshot> processes) => GetSystemResources();
        public void StartProcess(string fileNameOrPath) { }
        public void TerminateProcess(int processId) => TerminateBypassCalled = true;
    }

    private sealed class StubBlockedService : IBlockedProcessService
    {
        public Task<BlockedProcess> AddAsync(string processName, bool isEnabled = true, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<BlockedProcess>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BlockedProcess>>([]);
        public Task<bool> SetEnabledAsync(int id, bool isEnabled, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public Task<bool> RemoveAsync(int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }
}
