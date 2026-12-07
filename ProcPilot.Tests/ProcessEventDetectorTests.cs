using ProcPilot.Application.Interfaces;
using ProcPilot.Domain.Models;
using ProcPilot.Infrastructure.Services;

namespace ProcPilot.Tests;

public class ProcessEventDetectorTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Sample_DetectsStartsAndExitsAfterBaseline()
    {
        var source = new FakeMonitoringService { Processes = [Snapshot(1, Start)] };
        var detector = new ProcessEventDetector(source);
        Assert.Empty(detector.Sample());
        Assert.Empty(detector.Sample());

        source.Processes = [Snapshot(2, Start.AddMinutes(1))];
        var events = detector.Sample();
        Assert.Collection(events,
            e => { Assert.Equal(ProcessEventType.Exited, e.Type); Assert.Equal(1, e.Pid); },
            e => { Assert.Equal(ProcessEventType.Started, e.Type); Assert.Equal(2, e.Pid); });
    }

    [Fact]
    public void Sample_DetectsPidReuseAndPreservesKnownIdentityWhenDetailsAreUnavailable()
    {
        var source = new FakeMonitoringService { Processes = [Snapshot(1, Start)] };
        var detector = new ProcessEventDetector(source);
        detector.Sample();
        source.Processes = [new ProcessSnapshot { Pid = 1 }];
        Assert.Empty(detector.Sample());
        source.Processes = [Snapshot(1, Start.AddMinutes(1))];
        var events = detector.Sample();
        Assert.Collection(events,
            e => { Assert.Equal(ProcessEventType.Exited, e.Type); Assert.Equal(Start, e.StartedAt); Assert.Equal("test", e.ProcessName); },
            e => { Assert.Equal(ProcessEventType.Started, e.Type); Assert.Equal(Start.AddMinutes(1), e.StartedAt); });
    }

    [Fact]
    public void Sample_DoesNotReplaceBaselineWhenSamplingFails()
    {
        var source = new FakeMonitoringService { Processes = [Snapshot(1, Start)] };
        var detector = new ProcessEventDetector(source);
        detector.Sample();
        source.Fail = true;
        Assert.Throws<InvalidOperationException>(() => detector.Sample());
        source.Fail = false;
        source.Processes = [];
        Assert.Equal(ProcessEventType.Exited, Assert.Single(detector.Sample()).Type);
    }

    private static ProcessSnapshot Snapshot(int pid, DateTime start) =>
        new() { Pid = pid, Name = "test", StartedAt = start };

    [Fact]
    public void Sample_EmptyBaselineThenStartAndExit_UsesTheSameInstanceId()
    {
        var source = new FakeMonitoringService();
        var detector = new ProcessEventDetector(source);
        Assert.Empty(detector.Sample());
        source.Processes = [Snapshot(8, Start)];
        var started = Assert.Single(detector.Sample());
        Assert.NotEqual(Guid.Empty, started.InstanceId);
        Assert.Equal(ProcessEventType.Started, started.Type);
        Assert.Empty(detector.Sample());
        source.Processes = [];
        var exited = Assert.Single(detector.Sample());
        Assert.Equal(started.InstanceId, exited.InstanceId);
        Assert.Equal(ProcessEventType.Exited, exited.Type);
        Assert.Empty(detector.Sample());
    }

    [Fact]
    public void Sample_LearningStartTimeDoesNotCreateAnotherInstance()
    {
        var source = new FakeMonitoringService();
        var detector = new ProcessEventDetector(source);
        detector.Sample();
        source.Processes = [new ProcessSnapshot { Pid = 8 }];
        var started = Assert.Single(detector.Sample());
        source.Processes = [Snapshot(8, Start)];
        Assert.Empty(detector.Sample());
        source.Processes = [];
        var exited = Assert.Single(detector.Sample());
        Assert.Equal(started.InstanceId, exited.InstanceId);
        Assert.Equal(Start, exited.StartedAt);
        Assert.Equal("test", exited.ProcessName);
    }

    [Fact]
    public void Sample_CopiesInputAndAssignsNewIdentityToReusedPid()
    {
        var source = new FakeMonitoringService();
        var detector = new ProcessEventDetector(source);
        detector.Sample();
        var snapshot = Snapshot(5, Start);
        source.Processes = [snapshot];
        var first = Assert.Single(detector.Sample());
        snapshot.StartedAt = Start.AddHours(1);
        var changed = detector.Sample();
        Assert.Equal(2, changed.Count);
        Assert.Equal(first.InstanceId, changed[0].InstanceId);
        Assert.Equal(Start, changed[0].StartedAt);
        Assert.NotEqual(first.InstanceId, changed[1].InstanceId);
        Assert.Equal(ProcessEventType.Started, changed[1].Type);
    }

    private sealed class FakeMonitoringService : IProcessMonitoringService
    {
        public IReadOnlyList<ProcessSnapshot> Processes { get; set; } = [];
        public bool Fail { get; set; }
        public IReadOnlyList<ProcessSnapshot> GetProcessList() => Fail ? throw new InvalidOperationException() : Processes;
        public IReadOnlyList<ProcessSnapshot> GetRunningProcess() => throw new NotSupportedException();
        public SystemResourceSnapshot GetSystemResources() => throw new NotSupportedException();
        public SystemResourceSnapshot GetSystemResources(IReadOnlyList<ProcessSnapshot> processes) => throw new NotSupportedException();
        public void TerminateProcess(int processId) => throw new NotSupportedException();
        public void StartProcess(string fileNameOrPath) => throw new NotSupportedException();
    }
}
