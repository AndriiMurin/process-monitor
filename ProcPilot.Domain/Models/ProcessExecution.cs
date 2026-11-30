namespace ProcPilot.Domain.Models;

public class ProcessExecution
{
    public int Id { get; set; }
    // Null for history created before lifecycle tracking was introduced.
    public Guid? InstanceId { get; set; }
    public bool IsStartTimeEstimated { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public int Pid { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}
