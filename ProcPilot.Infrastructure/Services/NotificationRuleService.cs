using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Database;

namespace ProcPilot.Infrastructure.Services;

public class NotificationRuleService : INotificationRuleService
{
    private const int MaxProcessNameLength = 255;
    private const int GlobalSettingsId = 1;
    private readonly AppDbContext _dbContext;

    public NotificationRuleService(AppDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        _dbContext = dbContext;
    }

    public async Task<NotificationRule> AddRuleAsync(
        string processName,
        bool isEnabled = true,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = ValidateAndNormalizeProcessName(processName);

        return await ExecuteDbOperationAsync(async () =>
        {
            var exists = await _dbContext.NotificationRules
                .AsNoTracking()
                .AnyAsync(r => r.ProcessName == normalizedName, cancellationToken);

            if (exists)
            {
                throw new InvalidOperationException($"Notification rule for process '{normalizedName}' already exists.");
            }

            var rule = new NotificationRule
            {
                ProcessName = normalizedName,
                IsEnabled = isEnabled,
                CreatedAt = DateTime.UtcNow
            };

            _dbContext.NotificationRules.Add(rule);
            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
                return rule;
            }
            catch (DbUpdateException ex)
            {
                var duplicate = await _dbContext.NotificationRules
                    .AsNoTracking()
                    .AnyAsync(r => r.ProcessName == normalizedName, cancellationToken);
                if (duplicate)
                {
                    throw new InvalidOperationException($"Notification rule for process '{normalizedName}' already exists.", ex);
                }

                throw;
            }
            finally
            {
                _dbContext.Entry(rule).State = EntityState.Detached;
            }
        }, $"Failed to save notification rule for '{normalizedName}'.", cancellationToken);
    }

    public async Task<IReadOnlyList<NotificationRule>> GetAllRulesAsync(CancellationToken cancellationToken = default)
    {
        return await ExecuteDbOperationAsync<IReadOnlyList<NotificationRule>>(async () =>
            await _dbContext.NotificationRules
                .AsNoTracking()
                .OrderBy(r => r.ProcessName)
                .ToListAsync(cancellationToken),
            "Failed to retrieve notification rules.",
            cancellationToken);
    }

    public async Task<IReadOnlyList<NotificationRule>> GetActiveRulesAsync(CancellationToken cancellationToken = default)
    {
        return await ExecuteDbOperationAsync<IReadOnlyList<NotificationRule>>(async () =>
            await _dbContext.NotificationRules
                .AsNoTracking()
                .Where(r => r.IsEnabled)
                .OrderBy(r => r.ProcessName)
                .ToListAsync(cancellationToken),
            "Failed to retrieve active notification rules.",
            cancellationToken);
    }

    public async Task<NotificationRule?> UpdateRuleAsync(
        int id,
        string processName,
        bool isEnabled,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = ValidateAndNormalizeProcessName(processName);

        return await ExecuteDbOperationAsync<NotificationRule?>(async () =>
        {
            var rule = await _dbContext.NotificationRules
                .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

            if (rule is null)
            {
                return null;
            }

            try
            {
                var duplicate = await _dbContext.NotificationRules
                    .AsNoTracking()
                    .AnyAsync(r => r.Id != id && r.ProcessName == normalizedName, cancellationToken);

                if (duplicate)
                {
                    throw new InvalidOperationException($"Notification rule for process '{normalizedName}' already exists.");
                }

                rule.ProcessName = normalizedName;
                rule.IsEnabled = isEnabled;
                await _dbContext.SaveChangesAsync(cancellationToken);
                return rule;
            }
            finally
            {
                _dbContext.Entry(rule).State = EntityState.Detached;
            }
        }, $"Failed to update notification rule {id}.", cancellationToken);
    }

    public async Task<bool> DeleteRuleAsync(int id, CancellationToken cancellationToken = default)
    {
        return await ExecuteDbOperationAsync(async () =>
        {
            var rule = await _dbContext.NotificationRules
                .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

            if (rule is null)
            {
                return false;
            }

            try
            {
                _dbContext.NotificationRules.Remove(rule);
                await _dbContext.SaveChangesAsync(cancellationToken);
                return true;
            }
            finally
            {
                if (_dbContext.Entry(rule).State != EntityState.Detached)
                {
                    _dbContext.Entry(rule).State = EntityState.Detached;
                }
            }
        }, $"Failed to delete notification rule {id}.", cancellationToken);
    }

    public async Task<bool> AreNotificationsEnabledAsync(CancellationToken cancellationToken = default)
    {
        return await ExecuteDbOperationAsync(async () =>
        {
            var settings = await _dbContext.NotificationSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == GlobalSettingsId, cancellationToken);

            return settings?.IsEnabled ?? true;
        }, "Failed to read global notification settings.", cancellationToken);
    }

    public async Task SetNotificationsEnabledAsync(bool isEnabled, CancellationToken cancellationToken = default)
    {
        await ExecuteDbOperationAsync(async () =>
        {
            var existing = await _dbContext.NotificationSettings
                .FirstOrDefaultAsync(s => s.Id == GlobalSettingsId, cancellationToken);
            var isNew = existing is null;
            var settings = existing ?? new NotificationSettings { Id = GlobalSettingsId };
            settings.IsEnabled = isEnabled;
            settings.UpdatedAt = DateTime.UtcNow;

            if (isNew)
            {
                _dbContext.NotificationSettings.Add(settings);
            }

            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException) when (isNew)
            {
                _dbContext.Entry(settings).State = EntityState.Detached;
                var raced = await _dbContext.NotificationSettings
                    .FirstOrDefaultAsync(s => s.Id == GlobalSettingsId, cancellationToken);
                if (raced is null)
                {
                    throw;
                }

                settings = raced;
                settings.IsEnabled = isEnabled;
                settings.UpdatedAt = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            finally
            {
                _dbContext.Entry(settings).State = EntityState.Detached;
            }

            return true;
        }, "Failed to save global notification settings.", cancellationToken);
    }

    public async Task<bool> ShouldNotifyProcessAsync(string processName, CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeProcessName(processName, out var normalizedName, out _))
        {
            return false;
        }

        return await ExecuteDbOperationAsync(async () =>
        {
            var settings = await _dbContext.NotificationSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == GlobalSettingsId, cancellationToken);

            if (settings is { IsEnabled: false })
            {
                return false;
            }

            return await _dbContext.NotificationRules
                .AsNoTracking()
                .AnyAsync(r => r.IsEnabled && r.ProcessName == normalizedName, cancellationToken);
        }, $"Failed to evaluate notification rule for '{normalizedName}'.", cancellationToken);
    }

    private static string ValidateAndNormalizeProcessName(string processName)
    {
        if (!TryNormalizeProcessName(processName, out var normalizedName, out var error))
        {
            throw new ArgumentException(error, nameof(processName));
        }

        return normalizedName;
    }

    private static bool TryNormalizeProcessName(string? processName, out string normalizedName, out string error)
    {
        normalizedName = string.Empty;
        if (string.IsNullOrWhiteSpace(processName))
        {
            error = "Process name cannot be empty.";
            return false;
        }

        var trimmed = processName.Trim();
        if (trimmed.Length > MaxProcessNameLength)
        {
            error = $"Process name cannot exceed {MaxProcessNameLength} characters.";
            return false;
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\'))
        {
            error = "Process name contains invalid characters.";
            return false;
        }

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4].TrimEnd();
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "Process name cannot be empty.";
            return false;
        }

        normalizedName = trimmed.ToLowerInvariant();
        error = string.Empty;
        return true;
    }

    private static async Task<T> ExecuteDbOperationAsync<T>(
        Func<Task<T>> operation,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            return await operation();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            throw new InvalidOperationException(errorMessage, ex);
        }
    }
}
