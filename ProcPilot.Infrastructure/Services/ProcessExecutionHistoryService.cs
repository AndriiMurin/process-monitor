using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Database;

namespace ProcPilot.Infrastructure.Services
{
    public class ProcessExecutionHistoryService : IProcessExecutionHistoryService
    {
        private readonly AppDbContext _dbContext;

        public ProcessExecutionHistoryService(AppDbContext dbContext)
        {
            ArgumentNullException.ThrowIfNull(dbContext);
            _dbContext = dbContext;
        }

        public Task<IReadOnlyList<ProcessExecution>> GetOpenExecutionsAsync(CancellationToken cancellationToken = default) =>
            ExecuteDbOperationAsync<IReadOnlyList<ProcessExecution>>(async () =>
                await _dbContext.ProcessExecutions.AsNoTracking()
                    .Where(e => e.EndedAt == null && !e.IsStartTimeEstimated && e.InstanceId != null)
                    .ToListAsync(cancellationToken),
                "Failed to read open process executions.", cancellationToken);

        public async Task<ProcessExecution> AddExecutionAsync(
            ProcessExecution execution,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(execution);
            ArgumentException.ThrowIfNullOrWhiteSpace(execution.ProcessName);

            return await ExecuteDbOperationAsync(async () =>
            {
                if (execution.InstanceId.HasValue)
                {
                    var existing = await FindExistingExecutionAsync(execution, cancellationToken);
                    if (existing is not null) return existing;
                }

                _dbContext.ProcessExecutions.Add(execution);
                try
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException) when (execution.InstanceId.HasValue)
                {
                    // Another writer may already have stored this event. The unique
                    // index also protects against a retry after an uncertain commit.
                    _dbContext.Entry(execution).State = EntityState.Detached;
                    var existing = await FindExistingExecutionAsync(execution, cancellationToken);
                    if (existing is not null) return existing;
                    throw;
                }
                finally
                {
                    _dbContext.Entry(execution).State = EntityState.Detached;
                }
                return execution;
            }, "Failed to save process execution history entry.", cancellationToken);
        }

        public async Task<bool> UpdateEndedAtAsync(
            int id,
            DateTime endedAt,
            CancellationToken cancellationToken = default)
        {
            return await ExecuteDbOperationAsync(async () =>
            {
                var execution = await _dbContext.ProcessExecutions
                    .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

                if (execution is null)
                {
                    return false;
                }

                // Retrying completion must preserve the first observed exit time.
                execution.EndedAt ??= endedAt < execution.StartedAt ? execution.StartedAt : endedAt;
                await _dbContext.SaveChangesAsync(cancellationToken);
                _dbContext.Entry(execution).State = EntityState.Detached;
                return true;
            }, $"Failed to update end time for process execution {id}.", cancellationToken);
        }

        public async Task<IReadOnlyList<ProcessExecution>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            return await ExecuteDbOperationAsync<IReadOnlyList<ProcessExecution>>(async () =>
                await _dbContext.ProcessExecutions
                    .AsNoTracking()
                    .OrderByDescending(e => e.StartedAt)
                    .ThenByDescending(e => e.Id)
                    .ToListAsync(cancellationToken),
                "Failed to retrieve process execution history.",
                cancellationToken);
        }

        public async Task<IReadOnlyList<ProcessExecution>> GetByProcessNameAsync(
            string processName,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(processName);

            return await ExecuteDbOperationAsync<IReadOnlyList<ProcessExecution>>(async () =>
                await _dbContext.ProcessExecutions
                    .AsNoTracking()
                    .Where(e => EF.Functions.Collate(e.ProcessName, "NOCASE") == processName.Trim())
                    .OrderByDescending(e => e.StartedAt)
                    .ThenByDescending(e => e.Id)
                    .ToListAsync(cancellationToken),
                $"Failed to retrieve process execution history for '{processName}'.",
                cancellationToken);
        }

        private Task<ProcessExecution?> FindExistingExecutionAsync(
            ProcessExecution execution, CancellationToken cancellationToken) =>
            _dbContext.ProcessExecutions.AsNoTracking().FirstOrDefaultAsync(e =>
                e.InstanceId == execution.InstanceId ||
                (!execution.IsStartTimeEstimated && !e.IsStartTimeEstimated && e.InstanceId != null &&
                 e.Pid == execution.Pid && e.StartedAt == execution.StartedAt), cancellationToken);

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
}
