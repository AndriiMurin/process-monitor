using ProcPilot.Desktop.Infrastructure;

namespace ProcPilot.Desktop.Notifications;

public sealed class NotificationRuleViewModel : ViewModelBase
{
    private readonly ProcessNotificationService _service;
    private bool _isEnabled;

    public NotificationRuleViewModel(NotificationRule rule, ProcessNotificationService service)
    {
        Id = rule.Id;
        ProcessName = rule.ProcessName;
        _isEnabled = rule.IsEnabled;
        _service = service;
    }

    public Guid Id { get; }

    public string ProcessName { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (!SetProperty(ref _isEnabled, value))
            {
                return;
            }

            _service.SetRuleEnabled(Id, value);
        }
    }
}
