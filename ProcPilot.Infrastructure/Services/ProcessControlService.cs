using System.ComponentModel;
using System.Diagnostics;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services;

public class ProcessControlService : IProcessControlService
{
    private const int ErrorAccessDenied = 5;

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle",
        "system",
        "registry",
        "secure system",
        "smss",
        "csrss",
        "wininit",
        "services",
        "lsass",
        "winlogon",
        "svchost",
        "dwm",
        "fontdrvhost",
        "memory compression"
    };

    private readonly Func<int, IProcessTarget> _processLookup;

    public ProcessControlService()
        : this(pid => new SystemProcessTarget(Process.GetProcessById(pid)))
    {
    }

    internal ProcessControlService(Func<int, IProcessTarget> processLookup)
    {
        _processLookup = processLookup ?? throw new ArgumentNullException(nameof(processLookup));
    }

    public ProcessTerminationResult TerminateProcess(
        int pid,
        string? expectedProcessName = null,
        DateTime? expectedStartTimeUtc = null)
    {
        if (pid is 0 or 4 || pid == Environment.ProcessId)
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.ProtectedSystemProcess,
                $"Cannot terminate protected process (PID {pid}).");
        }

        if (IsProtectedProcessName(expectedProcessName))
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.ProtectedSystemProcess,
                $"Cannot terminate critical system process '{NormalizeProcessName(expectedProcessName)}' (PID {pid}).");
        }

        if (pid < 0)
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.NotFound,
                $"Process with PID {pid} was not found.");
        }

        IProcessTarget? process = null;
        try
        {
            try
            {
                process = _processLookup(pid);
            }
            catch (ArgumentException)
            {
                return new ProcessTerminationResult(
                    false,
                    ProcessTerminationStatus.NotFound,
                    $"Process with PID {pid} is not running.");
            }

            var actualName = process.ProcessName;
            if (IsProtectedProcessName(actualName))
            {
                return new ProcessTerminationResult(
                    false,
                    ProcessTerminationStatus.ProtectedSystemProcess,
                    $"Cannot terminate critical system process '{actualName}' (PID {pid}).");
            }

            if (!string.IsNullOrWhiteSpace(expectedProcessName))
            {
                var normalizedExpected = NormalizeProcessName(expectedProcessName);
                if (!string.Equals(actualName, normalizedExpected, StringComparison.OrdinalIgnoreCase))
                {
                    return new ProcessTerminationResult(
                        false,
                        ProcessTerminationStatus.NotFound,
                        $"Process PID {pid} ('{actualName}') does not match expected '{normalizedExpected}'.");
                }
            }

            if (process.HasExited)
            {
                return new ProcessTerminationResult(
                    false,
                    ProcessTerminationStatus.AlreadyExited,
                    $"Process (PID {pid}) has already exited.");
            }

            if (expectedStartTimeUtc.HasValue)
            {
                var expectedUtc = expectedStartTimeUtc.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(expectedStartTimeUtc.Value, DateTimeKind.Utc)
                    : expectedStartTimeUtc.Value.ToUniversalTime();
                var actualStartTimeUtc = process.StartTime.ToUniversalTime();
                if (Math.Abs((actualStartTimeUtc - expectedUtc).TotalMilliseconds) > 1)
                {
                    return new ProcessTerminationResult(
                        false,
                        ProcessTerminationStatus.NotFound,
                        $"Process PID {pid} start time does not match expected instance.");
                }
            }

            process.Kill();
            return new ProcessTerminationResult(
                true,
                ProcessTerminationStatus.Success,
                $"Process '{actualName}' (PID {pid}) was terminated.");
        }
        catch (InvalidOperationException)
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.AlreadyExited,
                $"Process (PID {pid}) has already exited.");
        }
        catch (UnauthorizedAccessException)
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.AccessDenied,
                $"Access denied when terminating process (PID {pid}).");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorAccessDenied)
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.AccessDenied,
                $"Access denied when terminating process (PID {pid}).");
        }
        catch (Win32Exception ex)
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.Failed,
                $"Failed to terminate process (PID {pid}): {ex.Message}");
        }
        catch (NotSupportedException ex)
        {
            return new ProcessTerminationResult(
                false,
                ProcessTerminationStatus.Failed,
                $"Cannot terminate process (PID {pid}): {ex.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static bool IsProtectedProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        return ProtectedProcessNames.Contains(NormalizeProcessName(processName));
    }

    internal static string NormalizeProcessName(string? processName)
    {
        var trimmed = processName?.Trim() ?? string.Empty;
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4].TrimEnd()
            : trimmed;
    }

    internal interface IProcessTarget : IDisposable
    {
        string ProcessName { get; }
        bool HasExited { get; }
        DateTime StartTime { get; }
        void Kill();
    }

    private sealed class SystemProcessTarget(Process process) : IProcessTarget
    {
        public string ProcessName => process.ProcessName;
        public bool HasExited => process.HasExited;
        public DateTime StartTime => process.StartTime;
        public void Kill() => process.Kill();
        public void Dispose() => process.Dispose();
    }
}
