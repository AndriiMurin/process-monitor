using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Desktop.Notifications;

public sealed class ProcessNotificationService : IProcessEventHandler
{
    private readonly object _gate = new();
    private readonly NotificationSettingsStore _store;
    private readonly List<NotificationRule> _rules;
    private readonly HashSet<Guid> _notifiedInstances = new();
    private bool _isEnabled;

    public ProcessNotificationService(NotificationSettingsStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        var settings = _store.Load();
        _isEnabled = settings.IsEnabled;
        _rules = settings.Rules
            .Where(rule => !string.IsNullOrWhiteSpace(rule.ProcessName))
            .Select(rule => new NotificationRule
            {
                Id = rule.Id == Guid.Empty ? Guid.NewGuid() : rule.Id,
                ProcessName = NormalizeProcessName(rule.ProcessName),
                IsEnabled = rule.IsEnabled
            })
            .GroupBy(rule => rule.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    public event EventHandler<ProcessNotification>? NotificationRaised;

    public string? LastError { get; private set; }

    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _isEnabled;
            }
        }
    }

    public IReadOnlyList<NotificationRule> GetRules()
    {
        lock (_gate)
        {
            return _rules.Select(CloneRule).ToArray();
        }
    }

    public void SetEnabled(bool isEnabled)
    {
        lock (_gate)
        {
            _isEnabled = isEnabled;
            SaveLocked();
        }
    }

    public NotificationRule? AddRule(string processName)
    {
        var normalizedName = NormalizeProcessName(processName);
        if (normalizedName.Length == 0)
        {
            return null;
        }

        lock (_gate)
        {
            if (_rules.Any(rule => string.Equals(rule.ProcessName, normalizedName, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            var rule = new NotificationRule { ProcessName = normalizedName };
            _rules.Add(rule);
            SaveLocked();
            return CloneRule(rule);
        }
    }

    public bool RemoveRule(Guid ruleId)
    {
        lock (_gate)
        {
            var removed = _rules.RemoveAll(rule => rule.Id == ruleId) > 0;
            if (removed)
            {
                SaveLocked();
            }

            return removed;
        }
    }

    public bool SetRuleEnabled(Guid ruleId, bool isEnabled)
    {
        lock (_gate)
        {
            var rule = _rules.FirstOrDefault(candidate => candidate.Id == ruleId);
            if (rule is null)
            {
                return false;
            }

            rule.IsEnabled = isEnabled;
            SaveLocked();
            return true;
        }
    }

    public Task HandleAsync(IReadOnlyList<ProcessEvent> events, CancellationToken cancellationToken = default)
    {
        List<ProcessNotification> notifications;
        lock (_gate)
        {
            notifications = new List<ProcessNotification>();
            if (!_isEnabled || events.Count == 0)
            {
                return Task.CompletedTask;
            }

            foreach (var processEvent in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (processEvent.Type != ProcessEventType.Started ||
                    !_rules.Any(rule => rule.IsEnabled && Matches(rule.ProcessName, processEvent.ProcessName)) ||
                    !_notifiedInstances.Add(processEvent.InstanceId))
                {
                    continue;
                }

                notifications.Add(new ProcessNotification(processEvent.ProcessName, processEvent.OccurredAt));
            }
        }

        foreach (var notification in notifications)
        {
            NotificationRaised?.Invoke(this, notification);
        }

        return Task.CompletedTask;
    }

    private void SaveLocked()
    {
        try
        {
            _store.Save(new NotificationSettings
            {
                IsEnabled = _isEnabled,
                Rules = _rules.Select(CloneRule).ToList()
            });
            LastError = null;
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
        }
    }

    private static bool Matches(string ruleName, string processName)
    {
        return string.Equals(ruleName, NormalizeProcessName(processName), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeProcessName(string? processName)
    {
        var name = processName?.Trim() ?? string.Empty;
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name[..^4]
            : name;
    }

    private static NotificationRule CloneRule(NotificationRule rule) => new()
    {
        Id = rule.Id,
        ProcessName = rule.ProcessName,
        IsEnabled = rule.IsEnabled
    };
}
