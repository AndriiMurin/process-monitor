using Microsoft.Data.Sqlite;
using ProcPilot.Infrastructure.Services;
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
        private MonitoringSession? _monitoring;
        private Task? _initialization;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            try
            {
                var services = new ServiceCollection();
                services.AddInfrastructure();
                services.AddSingleton<NotificationSettingsStore>();
                services.AddSingleton<ProcessNotificationService>();
                services.AddSingleton<IProcessEventHandler>(provider => provider.GetRequiredService<ProcessNotificationService>());
                services.AddSingleton<MonitoringSession>();
                services.AddTransient<MainWindow>();
                services.AddTransient<HistoryViewModel>();
                Services = services.BuildServiceProvider();

                _initialization = Task.Run(InitializeAsync);
                await _initialization;
                if (Dispatcher.HasShutdownStarted) return;

                _monitoring = Services.GetRequiredService<MonitoringSession>();
                _monitoring.Start();
                Services.GetRequiredService<MainWindow>().Show();
            }
            catch (Exception ex)
            {
                Trace.TraceError(ex.ToString());
                MessageBox.Show($"ProcPilot could not start.\n{ex.GetBaseException().Message}",
                    "ProcPilot", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        private static async Task InitializeAsync()
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await using var scope = Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await db.Database.MigrateAsync().ConfigureAwait(false);
                    break;
                }
                catch (SqliteException ex) when (attempt < 3 && ex.SqliteErrorCode is 5 or 6)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt)).ConfigureAwait(false);
                }
            }
            // Load notification settings off the dispatcher as well.
            Services.GetRequiredService<MonitoringSession>();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                if (_initialization is { IsCompleted: false })
                    _initialization.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                _monitoring?.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                (Services as IDisposable)?.Dispose();
            }
            catch (TimeoutException)
            {
                // Do not dispose services still in use by a blocked worker.
                Trace.TraceWarning("ProcPilot shutdown timed out. Pending history may be incomplete.");
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Unable to finish process monitoring: {ex}");
            }
            finally
            {
                base.OnExit(e);
            }
        }
    }
}
