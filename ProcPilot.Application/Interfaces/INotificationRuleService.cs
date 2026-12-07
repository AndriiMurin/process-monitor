using ProcPilot.Domain.Models;

namespace ProcPilot.Application.Interfaces;

/// <summary>
/// Manages process launch notification rules and global notification settings in SQLite.
/// Process names are normalized to lowercase without the ".exe" suffix to match monitoring snapshots.
/// </summary>
public interface INotificationRuleService
{
    Task<NotificationRule> AddRuleAsync(string processName, bool isEnabled = true, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NotificationRule>> GetAllRulesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns only rules with <see cref="NotificationRule.IsEnabled"/> set to true.</summary>
    Task<IReadOnlyList<NotificationRule>> GetActiveRulesAsync(CancellationToken cancellationToken = default);

    Task<NotificationRule?> UpdateRuleAsync(int id, string processName, bool isEnabled, CancellationToken cancellationToken = default);

    Task<bool> DeleteRuleAsync(int id, CancellationToken cancellationToken = default);

    Task<bool> AreNotificationsEnabledAsync(CancellationToken cancellationToken = default);

    Task SetNotificationsEnabledAsync(bool isEnabled, CancellationToken cancellationToken = default);

    Task<bool> ShouldNotifyProcessAsync(string processName, CancellationToken cancellationToken = default);
}
