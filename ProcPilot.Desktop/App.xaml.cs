using System.Windows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProcPilot.Infrastructure;
using ProcPilot.Infrastructure.Database;
using ProcPilot.Desktop.ViewModels;
using ProcPilot.Desktop.Notifications;
using ProcPilot.Application.Interfaces;
using System.Diagnostics;

namespace ProcPilot.Desktop
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : System.Windows.Application
    {
        public static IServiceProvider Services { get; private set; } = null!;
        private readonly CancellationTokenSource _monitoringCancellation = new();
        private Task? _monitoringTask;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            var services = new ServiceCollection();
            services.AddInfrastructure();
            services.AddSingleton<NotificationSettingsStore>();
            services.AddSingleton<ProcessNotificationService>();
            services.AddSingleton<IProcessEventHandler>(provider => provider.GetRequiredService<ProcessNotificationService>());
            services.AddTransient<MainWindow>();
            services.AddTransient<HistoryViewModel>();

            Services = services.BuildServiceProvider();

            // zastosowanie migracji
            using var scope = Services.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbContext.Database.Migrate();

            var coordinator = Services.GetRequiredService<IProcessEventCoordinator>();
            _monitoringTask = Task.Run(() => MonitorAsync(coordinator, _monitoringCancellation.Token));

            var window = Services.GetRequiredService<MainWindow>();
            window.Show();
        }

        private static async Task MonitorAsync(IProcessEventCoordinator coordinator, CancellationToken token)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                do
                {
                    await coordinator.PollAsync(token).ConfigureAwait(false);
                    if (coordinator.LastError is string error) Trace.TraceWarning(error);
                    if (Services.GetRequiredService<IProcessHistoryCoordinator>().LastError is string historyError)
                        Trace.TraceWarning(historyError);
                } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _monitoringCancellation.Cancel();
            try
            {
                _monitoringTask?.GetAwaiter().GetResult();
                // Give queued writes one final bounded attempt before disposing DI.
                using var flush = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var errors = Services.GetRequiredService<IProcessEventDispatcher>().DispatchAsync([], flush.Token)
                    .GetAwaiter().GetResult();
                foreach (var error in errors) Trace.TraceWarning(error);
                Services.GetRequiredService<IProcessHistoryCoordinator>().FlushAsync(flush.Token)
                    .GetAwaiter().GetResult();
                if (Services.GetRequiredService<IProcessHistoryCoordinator>().LastError is string historyError)
                    Trace.TraceWarning(historyError);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Unable to finish process history tracking: {ex.Message}");
            }
            finally
            {
                _monitoringCancellation.Dispose();
                (Services as IDisposable)?.Dispose();
                base.OnExit(e);
            }
        }
    }
}
