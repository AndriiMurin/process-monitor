namespace ProcPilot.Desktop.Notifications;

public sealed class NotificationRule
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string ProcessName { get; init; } = string.Empty;

    public bool IsEnabled { get; set; } = true;
}
