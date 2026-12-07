namespace ProcPilot.Domain.Models;

public class NotificationRule
{
    public int Id { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
