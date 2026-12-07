using ProcPilot.Desktop.Infrastructure;

namespace ProcPilot.Desktop.Notifications;

public sealed class NotificationToastViewModel : ViewModelBase
{
    public NotificationToastViewModel(ProcessNotification notification)
    {
        Id = Guid.NewGuid();
        ProcessName = notification.ProcessName;
        DetectedAt = notification.OccurredAt.ToLocalTime();
    }

    public Guid Id { get; }

    public string ProcessName { get; }

    public DateTime DetectedAt { get; }

    public string DetectedAtDisplay => DetectedAt.ToString("HH:mm:ss");
}
