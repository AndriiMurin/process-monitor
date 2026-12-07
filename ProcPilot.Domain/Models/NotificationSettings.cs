namespace ProcPilot.Domain.Models;

public class NotificationSettings
{
    public int Id { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
