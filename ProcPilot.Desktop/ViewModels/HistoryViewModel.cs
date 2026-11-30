using System.Collections.ObjectModel;
using System.Windows.Input;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Application.Interfaces;
using ProcPilot.Desktop.Infrastructure;
using ProcPilot.Domain.Models;

namespace ProcPilot.Desktop.ViewModels;

public sealed class HistoryViewModel : ViewModelBase, IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IProcessHistoryCoordinator _coordinator;
    private readonly CancellationTokenSource _cancellation = new();
    private bool _refreshing;
    private bool _disposed;
    private string _processName = string.Empty;
    private string _errorMessage = string.Empty;
    private string _monitoringError = string.Empty;
    private string _statisticsSummary = "Enter a process name to view its statistics.";

    public HistoryViewModel(IServiceScopeFactory scopes, IProcessHistoryCoordinator coordinator)
    {
        _scopes = scopes;
        _coordinator = coordinator;
        RefreshCommand = new RelayCommand(_ => _ = RefreshAsync());
    }

    public ObservableCollection<ProcessHistoryEntryViewModel> Entries { get; } = new();
    public bool HasHistory => Entries.Count > 0;
    public ICommand RefreshCommand { get; }
    public string ProcessName { get => _processName; set => SetProperty(ref _processName, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
    public string MonitoringError { get => _monitoringError; private set => SetProperty(ref _monitoringError, value); }
    public string StatisticsSummary { get => _statisticsSummary; private set => SetProperty(ref _statisticsSummary, value); }

    public async Task RefreshAsync()
    {
        if (_refreshing || _disposed) return;
        _refreshing = true;
        var name = ProcessName.Trim();
        var token = _cancellation.Token;
        try
        {
            MonitoringError = _coordinator.LastError is string error
                ? $"History tracking will retry ({_coordinator.PendingWriteCount} pending): {error}" : string.Empty;
            var result = await Task.Run(async () =>
            {
                await using var scope = _scopes.CreateAsyncScope();
                var history = scope.ServiceProvider.GetRequiredService<IProcessExecutionHistoryService>();
                var entries = name.Length == 0
                    ? await history.GetAllAsync(token)
                    : await history.GetByProcessNameAsync(name, token);
                var stats = name.Length == 0 ? null : await scope.ServiceProvider
                    .GetRequiredService<IProcessHistoryStatisticsService>().GetStatisticsAsync(name, token);
                return (entries, stats);
            }, token);

            if (_disposed || name != ProcessName.Trim()) return;
            Entries.Clear();
            foreach (var entry in result.entries) Entries.Add(new ProcessHistoryEntryViewModel(entry));
            OnPropertyChanged(nameof(HasHistory));
            StatisticsSummary = result.stats is { } stats
                ? $"Launches: {stats.LaunchCount}   |   Completed duration: {stats.TotalCompletedDuration:c}   |   Last start: {FormatDate(stats.LastStartedAt)}"
                : "Enter a process name to view its statistics.";
            ErrorMessage = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposed) ErrorMessage = $"Unable to load history: {ex.Message}";
        }
        finally { _refreshing = false; }
    }

    internal static string FormatDate(DateTime? date) => date.HasValue
        ? DateTime.SpecifyKind(date.Value, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
        : "Not recorded";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cancellation.Cancel();
        _cancellation.Dispose();
    }
}

public sealed class ProcessHistoryEntryViewModel(ProcessExecution execution)
{
    public string ProcessName => execution.ProcessName;
    public string Pid => execution.Pid.ToString();
    public string StartedAt => HistoryViewModel.FormatDate(execution.StartedAt) + (execution.IsStartTimeEstimated ? " (estimated)" : "");
    public string EndedAt => HistoryViewModel.FormatDate(execution.EndedAt);
    public string Duration => execution.EndedAt is DateTime end && end >= execution.StartedAt
        ? (end - execution.StartedAt).ToString("c") : "Not recorded";
}
