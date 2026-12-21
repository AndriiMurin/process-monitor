using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;

namespace ProcPilot.Infrastructure.Services
{
    public class ProcessMonitoringService : IProcessMonitoringService
    {
        private readonly Dictionary<int, CpuMeasurement> _previousMeasurements = new();
        private readonly object _readFailureLock = new();
        private readonly HashSet<(int Pid, string Property, DateTime? ProcessStartTime)> _reportedReadFailures = new();
        private readonly Dictionary<(int Pid, string Property), CachedReadFailure> _cachedReadFailures = new();
        private readonly Dictionary<(string Property, string Error), FailureAggregate> _pendingFailureSummary = new();
        private SystemCpuTimes? _previousSystemCpuTimes;
        private long _lastFailureSummaryTimestamp = Stopwatch.GetTimestamp();

        private static readonly TimeSpan AccessDeniedRetryInterval = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan FailureSummaryInterval = TimeSpan.FromSeconds(10);

        public IReadOnlyList<ProcessSnapshot> GetProcessList()
        {
            var snapshots = new List<ProcessSnapshot>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    var pid = process.Id;
                    snapshots.Add(ReadProcessIdentity(pid, () => process.ProcessName, () => process.StartTime));
                }
            }

            PruneReadFailures(snapshots);
            FlushReadFailureSummary();
            return snapshots;
        }

        public IReadOnlyList<ProcessSnapshot> GetRunningProcess()
        {
            var snapshots = new List<ProcessSnapshot>();
            var currentMeasurements = new Dictionary<int, CpuMeasurement>();

            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    var pid = process.Id;
                    var snapshot = ReadProcessIdentity(pid, () => process.ProcessName, () => process.StartTime);
                    var startTime = snapshot.StartedAt;

                    var workingSetBytes = TryRead(pid, startTime, nameof(Process.WorkingSet64), () => process.WorkingSet64);
                    if (workingSetBytes >= 0)
                    {
                        snapshot.RamMb = workingSetBytes / (1024.0 * 1024.0);
                    }

                    var totalProcessorTime = TryRead(pid, startTime, nameof(Process.TotalProcessorTime), () => process.TotalProcessorTime);
                    var sampledAt = DateTime.UtcNow;
                    var sampledTimestamp = Stopwatch.GetTimestamp();
                    if (startTime.HasValue)
                    {
                        var uptime = sampledAt - startTime.Value;
                        if (uptime >= TimeSpan.Zero)
                        {
                            snapshot.Uptime = uptime;
                        }
                    }

                    if (totalProcessorTime.HasValue)
                    {
                        if (_previousMeasurements.TryGetValue(pid, out var previous) &&
                            HasSameProcessIdentity(previous.StartTime, startTime))
                        {
                            snapshot.CpuPercent = CalculateCpuPercent(
                                previous.TotalProcessorTime,
                                totalProcessorTime.Value,
                                Stopwatch.GetElapsedTime(previous.SampledTimestamp, sampledTimestamp),
                                Environment.ProcessorCount);
                        }

                        currentMeasurements[pid] = new CpuMeasurement(
                            startTime, totalProcessorTime.Value, sampledTimestamp);
                    }

                    snapshots.Add(snapshot);
                }
            }

            _previousMeasurements.Clear();
            foreach (var measurement in currentMeasurements)
            {
                _previousMeasurements[measurement.Key] = measurement.Value;
            }

            PruneReadFailures(snapshots);
            FlushReadFailureSummary();

            return snapshots;
        }

        public SystemResourceSnapshot GetSystemResources() => GetSystemResources(GetRunningProcess());

        public SystemResourceSnapshot GetSystemResources(IReadOnlyList<ProcessSnapshot> processes)
        {
            ArgumentNullException.ThrowIfNull(processes);

            var systemCpuTimes = ReadSystemCpuTimes();
            var sampledAtUtc = DateTime.UtcNow;
            var sampledTimestamp = Stopwatch.GetTimestamp();
            double? cpuPercent = null;
            if (_previousSystemCpuTimes is SystemCpuTimes previous)
            {
                cpuPercent = CalculateSystemCpuPercent(
                    previous.Idle, previous.Kernel, previous.User,
                    systemCpuTimes.Idle, systemCpuTimes.Kernel, systemCpuTimes.User);
            }
            _previousSystemCpuTimes = systemCpuTimes;

            var memory = ReadMemoryStatus();
            if (memory.AvailablePhysicalMemory > memory.TotalPhysicalMemory)
            {
                throw new InvalidOperationException("Windows returned available physical memory greater than total physical memory.");
            }

            const double bytesPerMb = 1024.0 * 1024.0;
            var totalMemoryMb = memory.TotalPhysicalMemory / bytesPerMb;
            var availableMemoryMb = memory.AvailablePhysicalMemory / bytesPerMb;

            return new SystemResourceSnapshot
            {
                CpuPercent = cpuPercent,
                MemoryUsedMb = totalMemoryMb - availableMemoryMb,
                MemoryAvailableMb = availableMemoryMb,
                ProcessCount = processes.Count,
                SampledAtUtc = sampledAtUtc,
                SampledTimestamp = sampledTimestamp
            };
        }

        public void TerminateProcess(int processId)
        {
            if (processId <= 0 || processId == 4 || processId == Environment.ProcessId)
            {
                throw new InvalidOperationException("The selected process cannot be terminated.");
            }

            using var process = Process.GetProcessById(processId);
            if (ProcessControlService.IsProtectedProcessName(process.ProcessName))
            {
                throw new InvalidOperationException($"Cannot terminate critical system process '{process.ProcessName}'.");
            }

            process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
        }

        public void StartProcess(string fileNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(fileNameOrPath))
            {
                throw new ArgumentException("Enter an executable, command, or file path.", nameof(fileNameOrPath));
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = fileNameOrPath.Trim(),
                UseShellExecute = true
            });
        }

        internal static double? CalculateCpuPercent(
            TimeSpan previousProcessorTime,
            TimeSpan currentProcessorTime,
            TimeSpan elapsedTime,
            int processorCount)
        {
            if (processorCount <= 0 || elapsedTime <= TimeSpan.Zero ||
                currentProcessorTime < previousProcessorTime)
            {
                return null;
            }

            var processorMilliseconds =
                (double)currentProcessorTime.Ticks / TimeSpan.TicksPerMillisecond -
                (double)previousProcessorTime.Ticks / TimeSpan.TicksPerMillisecond;
            var percent = processorMilliseconds / elapsedTime.TotalMilliseconds / processorCount * 100;
            return double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : null;
        }

        internal static double? CalculateSystemCpuPercent(
            ulong previousIdle,
            ulong previousKernel,
            ulong previousUser,
            ulong currentIdle,
            ulong currentKernel,
            ulong currentUser)
        {
            if (currentIdle < previousIdle || currentKernel < previousKernel || currentUser < previousUser)
            {
                return null;
            }

            var idleDelta = (double)(currentIdle - previousIdle);
            var totalDelta = (double)(currentKernel - previousKernel) + (currentUser - previousUser);
            if (totalDelta <= 0 || idleDelta > totalDelta)
            {
                return null;
            }

            var percent = (totalDelta - idleDelta) / totalDelta * 100;
            return double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : null;
        }

        internal static bool HasSameProcessIdentity(DateTime? previousStartTime, DateTime? currentStartTime) =>
            previousStartTime.HasValue && currentStartTime.HasValue && previousStartTime == currentStartTime;

        internal ProcessSnapshot ReadProcessIdentity(int pid, Func<string> readName, Func<DateTime> readStartTime)
        {
            ArgumentNullException.ThrowIfNull(readName);
            ArgumentNullException.ThrowIfNull(readStartTime);

            var startTime = TryRead(pid, null, nameof(Process.StartTime), readStartTime)?.ToUniversalTime();
            var name = TryReadName(pid, startTime, readName);
            return new ProcessSnapshot
            {
                Pid = pid,
                Name = name,
                StartedAt = startTime
            };
        }

        private string TryReadName(int pid, DateTime? processStartTime, Func<string> read)
        {
            if (ShouldSkipCachedRead(pid, nameof(Process.ProcessName), processStartTime))
            {
                return string.Empty;
            }

            try
            {
                var name = read();
                ClearReadFailure(pid, nameof(Process.ProcessName));
                return name;
            }
            catch (Exception exception) when (IsExpectedProcessReadFailure(exception))
            {
                ReportReadFailure(pid, nameof(Process.ProcessName), processStartTime, exception);
                CacheAccessDeniedRead(pid, nameof(Process.ProcessName), processStartTime, exception);
                return string.Empty;
            }
        }

        private T? TryRead<T>(int pid, DateTime? processStartTime, string property, Func<T> read) where T : struct
        {
            if (ShouldSkipCachedRead(pid, property, processStartTime))
            {
                return null;
            }

            try
            {
                var result = read();
                ClearReadFailure(pid, property);
                return result;
            }
            catch (Exception exception) when (IsExpectedProcessReadFailure(exception))
            {
                ReportReadFailure(pid, property, processStartTime, exception);
                CacheAccessDeniedRead(pid, property, processStartTime, exception);
                return null;
            }
        }

        private static bool IsExpectedProcessReadFailure(Exception exception) =>
            exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException;

        private void ReportReadFailure(int pid, string property, DateTime? processStartTime, Exception exception)
        {
            var error = exception is Win32Exception win32Exception
                ? $"Win32 {win32Exception.NativeErrorCode}"
                : exception.GetType().Name;

            lock (_readFailureLock)
            {
                if (!_reportedReadFailures.Add((pid, property, processStartTime)))
                {
                    return;
                }

                var key = (property, error);
                if (!_pendingFailureSummary.TryGetValue(key, out var aggregate))
                {
                    aggregate = new FailureAggregate();
                    _pendingFailureSummary.Add(key, aggregate);
                }

                aggregate.Count++;
                if (aggregate.SamplePids.Count < 3)
                {
                    aggregate.SamplePids.Add(pid);
                }
            }
        }

        private void FlushReadFailureSummary()
        {
            string[] summary;
            lock (_readFailureLock)
            {
                var now = Stopwatch.GetTimestamp();
                var intervalTicks = (long)(FailureSummaryInterval.TotalSeconds * Stopwatch.Frequency);
                if (now - _lastFailureSummaryTimestamp < intervalTicks || _pendingFailureSummary.Count == 0)
                {
                    return;
                }

                summary = _pendingFailureSummary.Select(entry =>
                    $"{entry.Key.Property} / {entry.Key.Error}: {entry.Value.Count} process(es), sample PID(s) " +
                    string.Join(", ", entry.Value.SamplePids)).ToArray();
                _pendingFailureSummary.Clear();
                _lastFailureSummaryTimestamp = now;
            }

            Trace.TraceWarning("Process monitoring property reads were denied or unavailable: " + string.Join("; ", summary));
        }

        private void ClearReadFailure(int pid, string property)
        {
            lock (_readFailureLock)
            {
                _reportedReadFailures.RemoveWhere(failure => failure.Pid == pid && failure.Property == property);
                _cachedReadFailures.Remove((pid, property));
            }
        }

        private bool ShouldSkipCachedRead(int pid, string property, DateTime? processStartTime)
        {
            lock (_readFailureLock)
            {
                var key = (pid, property);
                if (!_cachedReadFailures.TryGetValue(key, out var failure))
                {
                    return false;
                }

                if (failure.ExpiresAtTimestamp <= Stopwatch.GetTimestamp() ||
                    failure.ProcessStartTime != processStartTime)
                {
                    _cachedReadFailures.Remove(key);
                    return false;
                }

                return true;
            }
        }

        private void CacheAccessDeniedRead(int pid, string property, DateTime? processStartTime, Exception exception)
        {
            if (exception is not UnauthorizedAccessException &&
                exception is not Win32Exception { NativeErrorCode: 5 })
            {
                return;
            }

            var expiresAt = Stopwatch.GetTimestamp() + (long)(AccessDeniedRetryInterval.TotalSeconds * Stopwatch.Frequency);
            lock (_readFailureLock)
            {
                _cachedReadFailures[(pid, property)] = new CachedReadFailure(processStartTime, expiresAt);
            }
        }

        private void PruneReadFailures(IReadOnlyList<ProcessSnapshot> snapshots)
        {
            var currentPids = snapshots.Select(snapshot => snapshot.Pid).ToHashSet();
            lock (_readFailureLock)
            {
                _reportedReadFailures.RemoveWhere(failure => !currentPids.Contains(failure.Pid));
                foreach (var key in _cachedReadFailures.Keys.Where(key => !currentPids.Contains(key.Pid)).ToArray())
                {
                    _cachedReadFailures.Remove(key);
                }
            }
        }

        private static SystemCpuTimes ReadSystemCpuTimes()
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetSystemTimes failed.");
            }

            return new SystemCpuTimes(idle.ToUInt64(), kernel.ToUInt64(), user.ToUInt64());
        }

        private static MemoryStatusEx ReadMemoryStatus()
        {
            var status = new MemoryStatusEx
            {
                Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
            };

            if (!GlobalMemoryStatusEx(ref status))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalMemoryStatusEx failed.");
            }

            return status;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            public uint LowDateTime;
            public uint HighDateTime;

            public readonly ulong ToUInt64() => ((ulong)HighDateTime << 32) | LowDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhysicalMemory;
            public ulong AvailablePhysicalMemory;
            public ulong TotalPageFile;
            public ulong AvailablePageFile;
            public ulong TotalVirtualMemory;
            public ulong AvailableVirtualMemory;
            public ulong AvailableExtendedVirtualMemory;
        }

        private readonly record struct CpuMeasurement(
            DateTime? StartTime, TimeSpan TotalProcessorTime, long SampledTimestamp);

        private readonly record struct SystemCpuTimes(ulong Idle, ulong Kernel, ulong User);

        private readonly record struct CachedReadFailure(DateTime? ProcessStartTime, long ExpiresAtTimestamp);

        private sealed class FailureAggregate
        {
            public int Count { get; set; }
            public HashSet<int> SamplePids { get; } = new();
        }
    }
}
