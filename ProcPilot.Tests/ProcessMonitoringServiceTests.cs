using ProcPilot.Infrastructure.Services;

using System.ComponentModel;

namespace ProcPilot.Tests
{
    public class ProcessMonitoringServiceTests
    {
        [Fact]
        public void GetRunningProcesses_ShouldReturnProcessesAndMeasurements()
        {
            var service = new ProcessMonitoringService();
            var processes = service.GetRunningProcess();

            Assert.NotEmpty(processes);
            Assert.All(processes, process =>
            {
                Assert.True(process.Pid >= 0);
                Assert.True(process.RamMb is null or >= 0);
                Assert.True(process.Uptime is null || process.Uptime >= TimeSpan.Zero);
                Assert.Null(process.CpuPercent);
            });
            var currentProcess = Assert.Single(processes, process => process.Pid == Environment.ProcessId);
            Assert.False(string.IsNullOrWhiteSpace(currentProcess.Name));

            var nextProcesses = service.GetRunningProcess();
            var nextCurrentProcess = Assert.Single(nextProcesses, process => process.Pid == Environment.ProcessId);
            Assert.NotNull(nextCurrentProcess.RamMb);
            Assert.NotNull(nextCurrentProcess.Uptime);
            Assert.InRange(nextCurrentProcess.CpuPercent ?? -1, 0, 100);
        }

        [Fact]
        public void CalculateCpuPercent_UsesElapsedTimeAndProcessorCount()
        {
            var percent = ProcessMonitoringService.CalculateCpuPercent(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(300),
                TimeSpan.FromSeconds(1),
                4);

            Assert.Equal(5, percent);
        }

        [Theory]
        [InlineData(200, 100, 1000, 4)]
        [InlineData(100, 200, 0, 4)]
        [InlineData(100, 200, -1000, 4)]
        [InlineData(100, 200, 1000, 0)]
        public void CalculateCpuPercent_ReturnsNullForInvalidMeasurements(
            int previousMs, int currentMs, int elapsedMs, int processors)
        {
            Assert.Null(ProcessMonitoringService.CalculateCpuPercent(
                TimeSpan.FromMilliseconds(previousMs),
                TimeSpan.FromMilliseconds(currentMs),
                TimeSpan.FromMilliseconds(elapsedMs),
                processors));
        }

        [Fact]
        public void CalculateCpuPercent_ClampsValuesAboveOneHundred()
        {
            var percent = ProcessMonitoringService.CalculateCpuPercent(
                TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), 1);

            Assert.Equal(100, percent);
        }

        [Fact]
        public void HasSameProcessIdentity_RequiresMatchingKnownStartTimes()
        {
            var startTime = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

            Assert.True(ProcessMonitoringService.HasSameProcessIdentity(startTime, startTime));
            Assert.False(ProcessMonitoringService.HasSameProcessIdentity(startTime, startTime.AddSeconds(1)));
            Assert.False(ProcessMonitoringService.HasSameProcessIdentity(null, startTime));
            Assert.False(ProcessMonitoringService.HasSameProcessIdentity(startTime, null));
        }

        [Fact]
        public void CalculateSystemCpuPercent_UsesIdleKernelAndUserDeltas()
        {
            var percent = ProcessMonitoringService.CalculateSystemCpuPercent(
                previousIdle: 100,
                previousKernel: 200,
                previousUser: 300,
                currentIdle: 150,
                currentKernel: 400,
                currentUser: 400);

            Assert.Equal(250d / 300d * 100d, percent!.Value, precision: 8);
        }

        [Theory]
        [InlineData(10UL, 10UL, 10UL, 9UL, 11UL, 11UL)]
        [InlineData(0UL, 10UL, 10UL, 1UL, 10UL, 10UL)]
        public void CalculateSystemCpuPercent_ReturnsNullForInvalidCounters(
            ulong previousIdle, ulong previousKernel, ulong previousUser,
            ulong currentIdle, ulong currentKernel, ulong currentUser)
        {
            Assert.Null(ProcessMonitoringService.CalculateSystemCpuPercent(
                previousIdle, previousKernel, previousUser, currentIdle, currentKernel, currentUser));
        }

        [Fact]
        public void ReadProcessIdentity_KeepsPidWhenNameAndStartTimeAreUnavailable()
        {
            var service = new ProcessMonitoringService();

            var snapshot = service.ReadProcessIdentity(
                43210,
                () => throw new Win32Exception(5, "Access is denied."),
                () => throw new UnauthorizedAccessException("Access is denied."));

            Assert.Equal(43210, snapshot.Pid);
            Assert.Equal(string.Empty, snapshot.Name);
            Assert.Null(snapshot.StartedAt);
        }

        [Fact]
        public void ReadProcessIdentity_CachesAccessDeniedUntilTheProcessInstanceChanges()
        {
            var service = new ProcessMonitoringService();
            var startTime = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var nameReads = 0;

            ProcPilot.Domain.Models.ProcessSnapshot ReadIdentity() => service.ReadProcessIdentity(
                43211,
                () =>
                {
                    nameReads++;
                    throw new Win32Exception(5, "Access is denied.");
                },
                () => startTime);

            Assert.Equal(string.Empty, ReadIdentity().Name);
            Assert.Equal(string.Empty, ReadIdentity().Name);
            Assert.Equal(1, nameReads);

            startTime = startTime.AddSeconds(1);
            Assert.Equal(string.Empty, ReadIdentity().Name);
            Assert.Equal(2, nameReads);
        }

        [Fact]
        public void GetSystemResources_ReturnsProcessAndMemoryData()
        {
            var service = new ProcessMonitoringService();

            var processes = service.GetRunningProcess();
            var resources = service.GetSystemResources(processes);

            Assert.Contains(processes, process => process.Pid == Environment.ProcessId);
            Assert.Equal(processes.Count, resources.ProcessCount);
            Assert.True(resources.ProcessCount > 0);
            Assert.True(resources.MemoryUsedMb >= 0);
            Assert.True(resources.MemoryAvailableMb >= 0);
            Assert.True(resources.MemoryTotalMb >= resources.MemoryUsedMb);
            Assert.Equal(DateTimeKind.Utc, resources.SampledAtUtc.Kind);
            Assert.True(resources.SampledTimestamp > 0);

            Thread.Sleep(100);
            var nextResources = service.GetSystemResources();
            Assert.NotNull(nextResources.CpuPercent);
            Assert.InRange(nextResources.CpuPercent!.Value, 0, 100);
        }

        [Fact]
        public void GetProcessList_ContainsCurrentProcessIdentity()
        {
            var service = new ProcessMonitoringService();

            var current = Assert.Single(service.GetProcessList(), process => process.Pid == Environment.ProcessId);

            Assert.False(string.IsNullOrWhiteSpace(current.Name));
            Assert.NotNull(current.StartedAt);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(4)]
        public void TerminateProcess_RejectsCriticalSystemPids(int pid)
        {
            var service = new ProcessMonitoringService();

            Assert.Throws<InvalidOperationException>(() => service.TerminateProcess(pid));
        }

        [Fact]
        public void TerminateProcess_RejectsTheCurrentProcess()
        {
            var service = new ProcessMonitoringService();

            Assert.Throws<InvalidOperationException>(() => service.TerminateProcess(Environment.ProcessId));
        }

        [Fact]
        public void StartProcess_RejectsAnEmptyPath()
        {
            var service = new ProcessMonitoringService();

            Assert.Throws<ArgumentException>(() => service.StartProcess(" "));
        }
    }
}
